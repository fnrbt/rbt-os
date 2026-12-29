// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_file_service.fsx
//
// Drives NtFileService through dispatch, over a real CowFs volume on a RAM disk.
// A cold reopen keeps only flushed blocks and closes nothing first, so it is
// also a crash with every handle still open.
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
let noMoreFiles = 0x80000006u
let invalidHandle = 0xC0000008u
let noSuchFile = 0xC000000Fu
let endOfFile = 0xC0000011u
let accessDenied = 0xC0000022u
let nameInvalid = 0xC0000033u
let nameNotFound = 0xC0000034u
let nameCollision = 0xC0000035u
let pathNotFound = 0xC000003Au
let sharingViolation = 0xC0000043u
let noEasOnFile = 0xC0000052u
let deletePending = 0xC0000056u
let fileIsADirectory = 0xC00000BAu
let directoryNotEmpty = 0xC0000101u
let notADirectory = 0xC0000103u
let cannotDelete = 0xC0000121u

let readData = 0x1u // also list directory
let writeData = 0x2u
let appendData = 0x4u
let readEa = 0x8u
let writeEa = 0x10u
let readAttributes = 0x80u
let writeAttributes = 0x100u
let delete = 0x10000u
let synchronize = 0x100000u
let readOnlyRights = 0x001200A9u
let all = 0x001F01FFu

let shareNone, shareRead, shareWrite, shareAll = 0u, 1u, 2u, 7u

let supersede, openExisting, createNew, openIf, overwrite, overwriteIf = 0u, 1u, 2u, 3u, 4u, 5u
let wasSuperseded, wasOpened, wasCreated, wasOverwritten, targetExists, targetMissing = 0u, 1u, 2u, 3u, 4u, 5u

let directoryFile = 0x1u
let nonDirectoryFile = 0x40u
let deleteOnClose = 0x1000u
let openByFileId = 0x2000u
let openForBackupIntent = 0x4000u

let attrReadOnly, attrHidden, attrDirectory, attrNormal = 0x1u, 0x2u, 0x10u, 0x80u

let opOpen, opQuery, opRead, opWrite, opFlush, opSetEof, opSetBasic, opDisposition = 1, 2, 3, 4, 5, 6, 7, 8
let opRename, opLink, opEnumerate, opCleanup, opClose, opDuplicate = 9, 10, 11, 12, 13, 14
let opQueryEa, opSetEa, opStreams, opSpace = 15, 16, 17, 18
let opSparse, opAllocation = 29, 32

// ---- Device: a volatile cache in front of durable blocks ----

let page = 4096
let capacity = 4096L

type Disk(image: Map<int64, byte[]>) =
    let mutable durable = image
    let mutable cache = image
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
            match check index data with
            | Error e -> Error e
            | Ok () ->
                match Map.tryFind index cache with
                | Some block -> Array.blit block 0 data 0 page
                | None -> Array.fill data 0 page 0uy
                Ok ()
          Write = fun index data ->
            match check index data with
            | Error e -> Error e
            | Ok () ->
                cache <- Map.add index (Array.copy data) cache
                Ok ()
          Flush = fun () ->
            durable <- cache
            Ok () }

// ---- Volumes and clients ----

/// NT time, moved only by the tests.
let mutable clock = 133000000000000000UL
let advance () =
    clock <- clock + 10000000UL
    clock

let scoped what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: %A" what e

let granted what (result: Result<'a, uint32>) : 'a =
    match result with
    | Ok value -> value
    | Error status -> failwithf "%s: status %08X" what status

let mount cow : NtFileService.Volume = NtFileService.mount cow (fun () -> clock) |> granted "mount"

let fresh () =
    let disk = Disk(Map.empty)
    disk, mount (CowFs.format disk.Device |> scoped "format")

let cold (disk: Disk) =
    let next = Disk(disk.Durable)
    next, mount (CowFs.openVolume next.Device |> scoped "cold open")

let grant volume holder root access : Client =
    NtFileService.grant volume holder 1UL (fun () -> true) (u16 root) access |> granted ("grant " + root)

/// A client over the whole volume with every right.
let full volume holder = grant volume holder "\\" all

// ---- Requests ----

let req op : Request = NtFileService.request op
let send (client: Client) (request: Request) : Reply = NtFileService.dispatch client request

let status what expected (reply: Reply) =
    if reply.Status <> expected then failwithf "%s: expected status %08X, got %08X" what expected reply.Status

let good what (reply: Reply) : Reply =
    status what success reply
    reply

/// For refusals whose exact status is not part of the contract.
let refused what (reply: Reply) =
    if reply.Status = success || reply.Status = 0x103u then failwithf "%s: unexpectedly got %08X" what reply.Status

/// Every open can query and wait; neither right takes part in sharing.
let openReq path access share disposition : Request =
    { req opOpen with
        Name = u16 path
        Access = access ||| readAttributes ||| synchronize
        Share = share
        Disposition = disposition }

let tryOpen client path access share : Reply = send client (openReq path access share openExisting)
let hold client path access share : uint64 = (tryOpen client path access share |> good ("open " + path)).Handle

let cleanup client h = send client { req opCleanup with Handle = h } |> good "cleanup" |> ignore
let close client h = send client { req opClose with Handle = h } |> good "close" |> ignore
let drop client h =
    cleanup client h
    close client h

let using client path access (body: uint64 -> 'a) : 'a =
    let h = hold client path access shareAll
    let result = body h
    drop client h
    result

let query client h : Reply = send client { req opQuery with Handle = h } |> good "query"
let info client path : Reply = using client path 0u (query client)
let readReply client h offset count : Reply =
    send client { req opRead with Handle = h; Offset = offset; Length = count }
let readAt client h offset count : byte[] = (readReply client h offset count |> good "read").Data
let writeReply client h offset data : Reply =
    send client { req opWrite with Handle = h; Offset = offset; Data = data }
let writeAt client h offset data = writeReply client h offset data |> good "write" |> ignore
let setEofReply client h size : Reply = send client { req opSetEof with Handle = h; Offset = size }
let setEof client h size = setEofReply client h size |> good "set end of file" |> ignore
let setSparse client h flag = send client { req opSparse with Handle = h; Flag = flag } |> good "set sparse" |> ignore
let allocateReply client h size : Reply = send client { req opAllocation with Handle = h; Offset = size }
let allocate client h size = allocateReply client h size |> good "set allocation" |> ignore
let flush client h = send client { req opFlush with Handle = h } |> good "flush" |> ignore
let dispose client h flag : Reply = send client { req opDisposition with Handle = h; Flag = flag }

let create client path =
    (send client (openReq path all shareAll createNew) |> good ("create " + path)).Handle
let put client path (data: byte[]) =
    let h = create client path
    if data.Length > 0 then writeAt client h 0UL data
    drop client h
let mkdir client path =
    let request : Request = { openReq path all shareAll createNew with Options = directoryFile }
    drop client (send client request |> good ("mkdir " + path)).Handle
let load client path : byte[] =
    using client path readData (fun h ->
        let size = int (query client h).Size
        if size = 0 then [||] else readAt client h 0UL size)

let exists client path =
    let reply = tryOpen client path 0u shareAll
    if reply.Status = nameNotFound then false
    else
        drop client (good ("probe " + path) reply).Handle
        true

let moveReply op client path target replace : Reply =
    using client path all (fun h ->
        send client { req op with Handle = h; Name = u16 target; Flag = replace })
let rename client path target = moveReply opRename client path target false |> good ("rename " + path) |> ignore
let link client path target = moveReply opLink client path target false |> good ("link " + path) |> ignore

let unlink client path =
    using client path delete (fun h -> dispose client h true |> good ("delete " + path) |> ignore)

/// Creates a file which goes away with its last open.
let temporary path : Request =
    { openReq path (delete ||| readData) shareAll createNew with Options = nonDirectoryFile ||| deleteOnClose }

/// Everything enumerated in one directory, sorted by name.
let entries client path : (string * Reply) list =
    using client path readData (fun h ->
        let rec next index : (string * Reply) list =
            if index > 1000UL then failwithf "%s: enumeration does not end" path
            let reply = send client { req opEnumerate with Handle = h; Offset = index }
            // NT reports an empty first scan with a status of its own.
            if reply.Status = noMoreFiles || (index = 0UL && reply.Status = noSuchFile) then []
            else
                let entry = good "enumerate" reply
                (text entry.Name, entry) :: next (index + 1UL)
        next 0UL |> List.sortBy fst)
let names client path = entries client path |> List.map fst

/// Stream names with their sizes, sorted by name.
let streams client path : (string * uint64) list =
    using client path readData (fun h ->
        let rec next index : (string * uint64) list =
            if index > 1000UL then failwithf "%s: stream enumeration does not end" path
            let reply = send client { req opStreams with Handle = h; Offset = index }
            if reply.Status <> success then [] else (text reply.Name, reply.Size) :: next (index + 1UL)
        next 0UL |> List.sortBy fst)

// ---- Extended attributes, as FILE_FULL_EA_INFORMATION ----

let packEas (items: (string * byte[]) list) : byte[] =
    items
    |> List.mapi (fun i (name: string, value: byte[]) ->
        let used = 9 + name.Length + value.Length
        let last = i = items.Length - 1
        let entry : byte[] = Array.zeroCreate (if last then used else (used + 3) &&& ~~~3)
        if not last then Array.blit (BitConverter.GetBytes(uint32 entry.Length)) 0 entry 0 4
        entry.[5] <- byte name.Length
        Array.blit (BitConverter.GetBytes(uint16 value.Length)) 0 entry 6 2
        Array.blit (ascii name) 0 entry 8 name.Length
        Array.blit value 0 entry (9 + name.Length) value.Length
        entry)
    |> Array.concat

let rec unpackEas (data: byte[]) start : (string * byte[]) list =
    let next = int (BitConverter.ToUInt32(data, start))
    let nameLength = int data.[start + 5]
    let valueLength = int (BitConverter.ToUInt16(data, start + 6))
    let item = Encoding.ASCII.GetString(data, start + 8, nameLength), Array.sub data (start + 9 + nameLength) valueLength
    if next = 0 then [ item ] else item :: unpackEas data (start + next)

let easOf client path : (string * byte[]) list =
    using client path readEa (fun h ->
        let reply = send client { req opQueryEa with Handle = h; Length = 65536 }
        if reply.Status = noEasOnFile then []
        else unpackEas (good "query EAs" reply).Data 0 |> List.sortBy fst)

let setEas client path data : Reply =
    using client path writeEa (fun h -> send client { req opSetEa with Handle = h; Data = data })

// ---- The whole visible state, for before and after comparisons ----

type Fact =
    { Path: string
      Identity: uint64
      Bytes: uint64
      Flags: uint32
      Times: uint64 * uint64
      LinkCount: uint32
      Eas: (string * byte[]) list
      Contents: (string * byte[]) list }

let rec describe client (path: string) : Fact list =
    entries client path
    |> List.collect (fun (name, entry) ->
        let child = path.TrimEnd('\\') + "\\" + name
        let found = info client child
        equal (child + " enumerated id") found.Id entry.Id
        equal (child + " enumerated size") found.Size entry.Size
        equal (child + " enumerated attributes") found.Attributes entry.Attributes
        equal (child + " enumerated EA size") found.Information entry.Information
        let isDirectory = found.Attributes &&& attrDirectory <> 0u
        let fact =
            { Path = child
              Identity = found.Id
              Bytes = found.Size
              Flags = found.Attributes
              Times = (found.Creation, found.LastWrite)
              LinkCount = found.Links
              Eas = easOf client child
              Contents =
                if isDirectory then []
                else streams client child |> List.map (fun (stream, _) -> stream, load client (child + stream)) }
        fact :: (if isDirectory then describe client child else []))

// ---- Handles and data ----

let sharing () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    put a "f" (ascii "base")

    // What the first open does not share is refused to the second.
    let h = hold a "f" readData shareRead
    status "writer against shared read" sharingViolation (tryOpen b "f" writeData shareAll)
    status "deleter against shared read" sharingViolation (tryOpen b "f" delete shareAll)
    status "same client conflicts too" sharingViolation (tryOpen a "f" writeData shareAll)
    drop b (hold b "f" readData shareRead)
    drop a h

    // What the first open already does must be shared by the second.
    let h = hold a "f" writeData shareAll
    status "reader not sharing write" sharingViolation (tryOpen b "f" readData shareRead)
    drop b (hold b "f" readData (shareRead ||| shareWrite))
    drop a h

    // Opens for metadata alone neither suffer nor cause conflicts, and each
    // stream has its own sharing.
    let h = hold a "f" (readData ||| writeData) shareNone
    status "exclusive" sharingViolation (tryOpen b "F" readData shareAll)
    let metadata = hold b "f" 0u shareNone
    equal "metadata size" 4UL (query b metadata).Size
    status "metadata handle cannot read" accessDenied (readReply b metadata 0UL 4)
    let request : Request = openReq "f:side" (readData ||| writeData) shareNone createNew
    drop b (send b request |> good "another stream").Handle
    drop a h
    drop a (hold a "f" all shareNone)
    drop b metadata

let duplicates () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    put a "f" (ascii "base")

    // A duplicate keeps the one open alive, along with its sharing.
    let h = hold a "f" (readData ||| writeData) shareNone
    let copy = (send a { req opDuplicate with Handle = h } |> good "duplicate").Handle
    drop a h
    status "open held by duplicate" sharingViolation (tryOpen b "f" readData shareAll)
    writeAt a copy 0UL (ascii "B")
    sameBytes "duplicate data" (ascii "Base") (readAt a copy 0UL 10)
    // Sharing ends with the last cleanup, before the last close.
    cleanup a copy
    drop b (hold b "f" readData shareNone)
    close a copy
    for old in [ h; copy ] do
        status "closed handle" invalidHandle (send a { req opQuery with Handle = old })

    // Separate opens each hold their own sharing.
    let first, second = hold a "f" readData shareRead, hold a "f" readData shareRead
    drop a first
    status "second open remains" sharingViolation (tryOpen b "f" writeData shareAll)
    sameBytes "second open reads" (ascii "Base") (readAt a second 0UL 10)
    drop a second
    drop b (hold b "f" writeData shareNone)

let data () =
    let disk, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    put a "f" [||]
    let writer, reader = hold a "f" (readData ||| writeData ||| appendData) shareAll, hold b "f" readData shareAll
    status "read empty file" endOfFile (readReply b reader 0UL 1)
    let big = pattern 1 10000
    equal "size after write" 10000UL (writeReply a writer 0UL big |> good "write").Size
    sameBytes "live read" big (readAt b reader 0UL 10000)
    sameBytes "short read" (Array.skip 9990 big) (readAt b reader 9990UL 100)
    status "read at end" endOfFile (readReply b reader 10000UL 1)
    equal "overwrite keeps size" 10000UL (writeReply a writer 5UL (ascii "xyz") |> good "overwrite").Size
    let append : Request = { req opWrite with Handle = writer; Data = ascii "tail"; Flag = true }
    equal "size after append" 10004UL (send a append |> good "append").Size
    let expected = Array.concat [ Array.take 5 big; ascii "xyz"; Array.skip 8 big; ascii "tail" ]
    sameBytes "live edits" expected (readAt b reader 0UL 20000)
    equal "live size" 10004UL (query b reader).Size

    // An append-only handle must never damage what is there.
    let appender = hold b "f" appendData shareAll
    writeReply b appender 0UL (ascii "zz") |> ignore
    sameBytes "append-only handle" expected (readAt a writer 0UL 10004)
    drop b appender

    let space () = send a (req opSpace) |> good "volume space"
    let before = space ()
    equal "free space is within the volume" true (before.Allocation > 0UL && before.Allocation <= before.Size)
    for i in 0 .. 15 do writeAt a writer (uint64 (i * 65536)) (pattern i 65536)
    let after = space ()
    equal "total space is fixed" before.Size after.Size
    equal "data uses space" true (before.Allocation - after.Allocation >= 900000UL && after.Allocation < before.Allocation)
    flush a writer
    let _, volume = cold disk
    let c = full volume 1UL
    using c "f" readData (fun h ->
        for i in 0 .. 15 do sameBytes "flushed data" (pattern i 65536) (readAt c h (uint64 (i * 65536)) 65536))

let sparse () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    // Far larger than the 16 MiB disk, so the hole cannot be stored.
    let far = (5UL <<< 30) + 123UL
    put a "big" (ascii "head")
    let h = hold a "big" (readData ||| writeData) shareAll
    equal "sparse write size" (far + 4UL) (writeReply a h far (ascii "tail") |> good "far write").Size
    setEof a h (far + 100UL)
    let check client h =
        equal "sparse size" (far + 100UL) (query client h).Size
        sameBytes "sparse head" (Array.append (ascii "head") (Array.zeroCreate 16)) (readAt client h 0UL 20)
        sameBytes "hole across 4 GiB" (Array.zeroCreate 20) (readAt client h ((1UL <<< 32) - 10UL) 20)
        sameBytes "sparse tail" (Array.concat [ Array.zeroCreate 6; ascii "tail"; Array.zeroCreate 10 ])
            (readAt client h (far - 6UL) 20)
    check a h
    flush a h
    let _, again = cold disk
    let c = full again 1UL
    using c "big" readData (check c)

    // Regrown bytes are zero, not what the file held before.
    let old = pattern 1 20000
    put a "cut" old
    let h = hold a "cut" (readData ||| writeData) shareAll
    for size in [ 9000; 4096; 3 ] do
        setEof a h (uint64 size)
        equal "truncated size" (uint64 size) (query a h).Size
        setEof a h 20000UL
        sameBytes "regrown" (Array.append (Array.take size old) (Array.zeroCreate (20000 - size))) (readAt a h 0UL 20000)
    setEof a h 2UL
    writeAt a h 6000UL (ascii "x")
    let expected = Array.concat [ Array.take 2 old; Array.zeroCreate 5998; ascii "x" ]
    flush a h
    let _, again = cold disk
    sameBytes "write past end after truncation" expected (load (full again 1UL) "cut")

// ---- Deletion ----

let deletion () =
    let disk, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    put a "f" (ascii "doomed")
    let h, other = hold a "f" delete shareAll, hold b "f" readData shareAll
    dispose a h true |> good "mark" |> ignore
    equal "marked" true (query b other).Pending
    status "open while pending" deletePending (tryOpen b "f" 0u shareAll)
    dispose a h false |> good "cancel" |> ignore
    equal "cancelled" false (query b other).Pending
    drop b (hold b "f" readData shareAll)

    // The name outlives the deleting handle until the last open goes.
    dispose a h true |> good "mark again" |> ignore
    drop a h
    status "pending on another open" deletePending (tryOpen a "f" 0u shareAll)
    sameBytes "pending data" (ascii "doomed") (readAt b other 0UL 10)
    drop b other
    equal "deleted" false (exists a "f")

    let h = (send a (temporary "temp") |> good "delete on close").Handle
    let copy = (send a { req opDuplicate with Handle = h } |> good "duplicate").Handle
    drop a h
    equal "duplicate defers deletion" true (exists b "temp")
    cleanup a copy
    equal "deleted at last cleanup" false (exists b "temp")
    close a copy
    let h = (send a (temporary "temp") |> good "delete on close").Handle
    let other = hold b "temp" readData shareAll
    drop a h
    status "delete on close is pending" deletePending (tryOpen a "temp" 0u shareAll)
    drop b other
    equal "deleted after other open" false (exists a "temp")

    mkdir a "dir"
    put a "dir\\child" (ascii "kept")
    using a "dir" delete (fun h -> status "delete full directory" directoryNotEmpty (dispose a h true))
    let request : Request = { openReq "locked" all shareAll createNew with Attributes = attrReadOnly }
    drop a (send a request |> good "create read-only").Handle
    using a "locked" delete (fun h -> status "delete read-only file" cannotDelete (dispose a h true))
    using a "locked" readData (fun h -> status "delete without right" accessDenied (dispose a h true))
    equal "refused deletions" [ "dir"; "locked" ] (names a "\\")
    unlink a "dir\\child"
    unlink a "dir"
    put a "last" [||]
    using a "last" writeData (flush a)
    equal "deletions are durable" [ "last"; "locked" ] (names (full (snd (cold disk)) 1UL) "\\")

/// Delete on close is only an intent until its own open is cleaned up, unlike
/// an explicit disposition, which is pending at once.
let deleteOnCloseIntent () =
    let disk, volume = fresh ()
    let other = full volume 1UL
    put other "kept" [||]
    let live = ref true
    let mortal holder =
        NtFileService.grant volume holder 1UL (fun () -> live.Value) (u16 "\\") all |> granted "mortal client"

    let a = mortal 2UL
    let h = (send a (temporary "temp") |> good "delete on close").Handle
    equal "intent is not pending" false (query a h).Pending
    status "intent still needs delete sharing" sharingViolation
        (tryOpen other "temp" readData (shareRead ||| shareWrite))
    let survivor = hold other "temp" (readData ||| writeData) shareAll
    equal "second open leaves it an intent" (false, false) ((query a h).Pending, (query other survivor).Pending)
    writeAt other survivor 0UL (ascii "alive")

    // Revocation must clean up although the client itself is already dead.
    live.Value <- false
    NtFileService.revoke a
    equal "revocation makes it pending" true (query other survivor).Pending
    status "open after revocation" deletePending (tryOpen other "temp" 0u shareAll)
    sameBytes "survivor still reads" (ascii "alive") (readAt other survivor 0UL 10)
    cleanup other survivor
    equal "unlinked by cleanup, before close" [ "kept" ] (names other "\\")
    equal "name is free before close" false (exists other "temp")
    close other survivor

    // With no other open, revocation is itself the last cleanup.
    live.Value <- true
    let b = mortal 3UL
    send b (temporary "alone") |> good "delete on close" |> ignore
    equal "present before revocation" [ "alone"; "kept" ] (names other "\\")
    live.Value <- false
    NtFileService.revoke b
    equal "unlinked by revocation" [ "kept" ] (names other "\\")
    using other "kept" writeData (flush other)
    equal "deletions are durable" [ "kept" ] (names (full (snd (cold disk)) 1UL) "\\")

let replacement () =
    let disk, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let free client = (send client (req opSpace) |> good "volume space").Allocation
    let baseline = free a
    // The replaced file is large enough to show up in free space.
    let chunk i = pattern i 65536
    let h = create a "target"
    for i in 0 .. 15 do writeAt a h (uint64 (i * 65536)) (chunk i)
    drop a h
    put a "source" (ascii "new")
    let reclaimed client = free client + 500000UL > baseline

    status "no silent replacement" nameCollision (moveReply opRename a "source" "target" false)
    let guard = hold b "target" readData (shareRead ||| shareWrite)
    // Opening the source is fine; only the target refuses deletion.
    refused "replace target not sharing delete" (moveReply opRename a "source" "target" true)
    drop b guard
    equal "both files remain" [ "source"; "target" ] (names a "\\")
    equal "target keeps its data" 1048576UL (info a "target").Size

    let old = hold b "target" readData shareAll
    moveReply opRename a "source" "target" true |> good "replace" |> ignore
    let check client =
        equal "replaced names" [ "target" ] (names client "\\")
        sameBytes "replacement" (ascii "new") (load client "target")
    check a
    for i in [ 0; 9; 15 ] do sameBytes "detached data" (chunk i) (readAt b old (uint64 (i * 65536)) 65536)
    equal "detached file still uses space" false (reclaimed a)
    using a "target" writeData (flush a)

    // Power fails with the detached file open: nothing can reach it again, so
    // a cold mount must give its space back.
    let _, volume = cold disk
    let c = full volume 1UL
    check c
    put c "later" (ascii "x")
    equal "crash orphan reclaimed" true (reclaimed c)

    drop b old
    put a "later" (ascii "x")
    put a "latest" (ascii "x")
    equal "closed orphan reclaimed" true (reclaimed a)
    sameBytes "replacement survives reclamation" (ascii "new") (load a "target")

// ---- Names ----

let hardLinks () =
    let disk, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    mkdir a "dir"
    put a "one" (ascii "data")
    put a "taken" (ascii "other")
    let id = (info a "one").Id
    equal "distinct files" false (id = (info a "taken").Id)
    link a "one" "dir\\two"
    status "link collision" nameCollision (moveReply opLink a "one" "taken" false)
    status "link to directory" fileIsADirectory (moveReply opLink a "dir" "other" false)
    let one, two = hold a "one" (writeData ||| delete) shareAll, hold b "dir\\two" readData shareAll
    for client, h, path in [ a, one, "\\one"; b, two, "\\dir\\two" ] do
        let found = query client h
        equal "shared identity" (id, 2u) (found.Id, found.Links)
        equal "name of this link" path (text found.Name)
    writeAt a one 0UL (ascii "DA")
    sameBytes "links share data" (ascii "DAta") (readAt b two 0UL 10)

    dispose a one true |> good "unlink one name" |> ignore
    drop a one
    drop b two
    let check client =
        equal "unlinked name" false (exists client "one")
        let found = info client "dir\\two"
        equal "surviving link" (id, 1u) (found.Id, found.Links)
        sameBytes "surviving data" (ascii "DAta") (load client "dir\\two")
    check a
    using a "dir\\two" writeData (flush a)
    check (full (snd (cold disk)) 1UL)
    unlink a "dir\\two"
    equal "last link removed" [] (names a "dir")

/// The two steps of FILE_LINK_INFORMATION: open the target's directory, then
/// link the source into it by leaf name.
let linkRights () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    mkdir a "dir"
    put a "source" (ascii "data")
    put a "dir\\taken" (ascii "other")
    let before = describe a "\\"
    let id = (info a "source").Id
    // Exact rights, without those which openReq adds.
    let openSource access : Request =
        { openReq "source" 0u shareAll openExisting with Access = access ||| synchronize }
    let openTarget path : Request =
        { openReq path 0u (shareRead ||| shareWrite) openExisting with
            Access = writeData ||| synchronize
            Options = openForBackupIntent
            Flag = true }
    let linkTo source directory name : Request =
        { req opLink with Handle = source; Related = directory; Name = u16 name }
    let target path information =
        let reply = send a (openTarget path) |> good ("open target directory of " + path)
        equal ("target " + path) information reply.Information
        reply.Handle

    // Every right but the one needed, DELETE included, is not enough.
    let directory = target "\\dir\\new" targetMissing
    for what, access in [ "read", readData; "delete", delete; "all others", all &&& ~~~writeAttributes ] do
        let h = (send a (openSource access) |> good ("open source: " + what)).Handle
        status ("link with " + what) accessDenied (send a (linkTo h directory "new"))
        drop a h
    drop a directory
    equal "refused links changed nothing" before (describe a "\\")

    // The source handle is not enough either: its client must be allowed to
    // add to the destination, and a reader cannot even open such a source.
    let reader = grant volume 2UL "\\" readOnlyRights
    let changer = grant volume 3UL "\\" (readOnlyRights ||| writeAttributes)
    status "reader opens source to link" accessDenied (send reader (openSource writeAttributes))
    for what, client, access in [ "reader", reader, readData; "attribute writer", changer, writeAttributes ] do
        status (what + " opens target directory") accessDenied (send client (openTarget "\\dir\\new"))
        let h = (send client (openSource access) |> good (what + " opens source")).Handle
        let readable = hold client "dir" readData shareAll
        refused (what + " links by path") (send client (linkTo h 0UL "\\dir\\new"))
        refused (what + " links by directory") (send client (linkTo h readable "new"))
        drop client readable
        drop client h
        equal (what + " changed nothing") before (describe a "\\")

    let source = (send a (openSource writeAttributes) |> good "open source").Handle
    let directory = target "\\dir\\taken" targetExists
    status "link over existing" nameCollision (send a (linkTo source directory "taken"))
    drop a directory
    equal "collision changed nothing" before (describe a "\\")
    let directory = target "\\dir\\new" targetMissing
    send a (linkTo source directory "new") |> good "link with write attributes only" |> ignore
    drop a directory
    drop a source
    drop a (target "\\dir\\new" targetExists)
    using a "source" writeData (flush a)
    let check client =
        equal "linked names" [ "new"; "taken" ] (names client "dir")
        for path in [ "source"; "dir\\new" ] do
            let found = info client path
            equal (path + " identity") (id, 2u) (found.Id, found.Links)
            sameBytes (path + " data") (ascii "data") (load client path)
        sameBytes "existing target kept" (ascii "other") (load client "dir\\taken")
    check a
    check (full (snd (cold disk)) 1UL)

let renaming () =
    let disk, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    mkdir a "Dir"
    mkdir a "Dir\\Sub"
    let accented = "\u00C9t\u00E9 \u6587.txt"
    put a "Hello.txt" (ascii "hi")
    put a accented (ascii "unicode")
    let id = (info a "Hello.txt").Id
    equal "insensitive lookup" id (info b "HELLO.TXT").Id
    equal "insensitive beyond ASCII" (info a accented).Id (info a "\u00E9T\u00C9 \u6587.TXT").Id
    status "insensitive collision" nameCollision (send a (openReq "hello.TXT" all shareAll createNew))
    equal "stored spelling" (List.sort [ "Dir"; "Hello.txt"; accented ]) (names a "\\")

    // Changing only the case is not a collision with itself.
    let h = hold b "hello.txt" readData shareAll
    rename a "hello.txt" "HELLO.txt"
    equal "case-only rename" (List.sort [ "Dir"; "HELLO.txt"; accented ]) (names a "\\")
    equal "open name follows" "\\HELLO.txt" (text (query b h).Name)
    equal "identity kept" id (query b h).Id
    drop b h

    rename a "HELLO.txt" "dir\\sub\\deep"
    let h = hold b "Dir\\Sub\\deep" (readData ||| writeData) shareAll
    rename a "Dir" "Moved"
    equal "name under renamed ancestor" "\\Moved\\Sub\\deep" (text (query b h).Name)
    writeAt b h 0UL (ascii "HI")
    flush b h
    let check client =
        equal "old ancestor" false (exists client "Dir")
        sameBytes "moved data" (ascii "HI") (load client "Moved\\Sub\\deep")
        equal "moved identity" id (info client "Moved\\Sub\\deep").Id
    check a
    drop b h
    refused "move into descendant" (moveReply opRename a "Moved" "Moved\\Sub\\Moved" false)
    status "rename into missing directory" pathNotFound (moveReply opRename a "Moved" "missing\\x" false)

    // Targets may be relative to an open directory.
    let directory = hold a "Moved" all shareAll
    using a accented all (fun h ->
        let request : Request = { req opRename with Handle = h; Related = directory; Name = u16 "plain" }
        send a request |> good "relative rename" |> ignore
        let request : Request = { req opLink with Handle = h; Related = directory; Name = u16 "linked" }
        send a request |> good "relative link" |> ignore
        flush a h)
    drop a directory
    equal "relative targets" [ "Sub"; "linked"; "plain" ] (names a "Moved")
    let _, volume = cold disk
    check (full volume 1UL)

/// Without a related directory, a bare name means the source's own directory as
/// it is now. Any backslash makes the path start at the scope root instead.
let bareTargets () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    for path in [ "dir"; "dir\\sub"; "dir\\inner" ] do mkdir a path
    put a "dir\\f" (ascii "data")
    put a "taken" (ascii "root")
    put a "dir\\busy" (ascii "busy")
    let id = (info a "dir\\f").Id
    let h = hold a "dir\\f" all shareAll
    let target op name : Reply = send a { req op with Handle = h; Name = u16 name }
    // The root's own "taken" is not in the way, but a sibling is.
    target opRename "taken" |> good "bare rename" |> ignore
    equal "name after bare rename" "\\dir\\taken" (text (query a h).Name)
    status "bare rename collision" nameCollision (target opRename "BUSY")
    status "bare link collision" nameCollision (target opLink "busy")
    target opLink "linked" |> good "bare link" |> ignore
    equal "both stay beside the source" [ "busy"; "inner"; "linked"; "sub"; "taken" ] (names a "dir")
    equal "nothing reached the root" [ "dir"; "taken" ] (names a "\\")

    // The directory is the current one, not that of the open.
    rename a "dir\\taken" "dir\\sub\\moved"
    target opRename "again" |> good "bare rename after a move" |> ignore
    equal "current directory" [ "again" ] (names a "dir\\sub")
    rename a "dir" "\\top"
    target opRename "last" |> good "bare rename under a renamed directory" |> ignore
    equal "current path" "\\top\\sub\\last" (text (query a h).Name)

    target opRename "top\\two" |> good "several components start at the root" |> ignore
    equal "from the scope root" "\\top\\two" (text (query a h).Name)
    target opRename "\\one" |> good "absolute name" |> ignore
    equal "absolute" "\\one" (text (query a h).Name)
    drop a h
    rename a "top\\inner" "renamed"
    equal "bare directory rename" [ "busy"; "linked"; "renamed"; "sub" ] (names a "top")

    using a "one" writeData (flush a)
    let check client =
        equal "root names" [ "one"; "taken"; "top" ] (names client "\\")
        equal "directory names" [ "busy"; "linked"; "renamed"; "sub" ] (names client "top")
        for path in [ "one"; "top\\linked" ] do
            let found = info client path
            equal (path + " identity") (id, 2u) (found.Id, found.Links)
    check a
    check (full (snd (cold disk)) 1UL)

    // A narrower client's bare names stay below its own root.
    let _, volume = fresh ()
    let a = full volume 1UL
    mkdir a "top"
    mkdir a "top\\sub"
    let scoped = grant volume 2UL "\\top" all
    using scoped "sub" all (fun h ->
        send scoped { req opRename with Handle = h; Name = u16 "deep" } |> good "bare rename in scope" |> ignore)
    using scoped "\\" all (fun h ->
        status "bare rename of the scope root" accessDenied (send scoped { req opRename with Handle = h; Name = u16 "x" }))
    equal "scope root stays" ([ "top" ], [ "deep" ]) (names a "\\", names a "top")

let opens () =
    let _, volume = fresh ()
    let a = full volume 1UL
    // Each disposition on a missing file, then on one holding data.
    let created, opened, missing = (success, wasCreated), (success, wasOpened), (nameNotFound, 0u)
    for name, disposition, onMissing, onExisting, keeps in
        [ "supersede", supersede, created, (success, wasSuperseded), false
          "open", openExisting, missing, opened, true
          "create", createNew, created, (nameCollision, 0u), true
          "open if", openIf, created, opened, true
          "overwrite", overwrite, missing, (success, wasOverwritten), false
          "overwrite if", overwriteIf, created, (success, wasOverwritten), false ] do
        let attempt path (want, information) =
            let reply = send a (openReq path all shareAll disposition)
            status (name + " " + path) want reply
            if want = success then
                equal (name + " result") information reply.Information
                equal (name + " reply describes the open") (query a reply.Handle).Id reply.Id
                drop a reply.Handle
        attempt "missing" onMissing
        equal (name + " created") (fst onMissing = success) (exists a "missing")
        if exists a "missing" then unlink a "missing"
        put a "present" (ascii "data")
        attempt "present" onExisting
        sameBytes (name + " contents") (if keeps then ascii "data" else [||]) (load a "present")
        unlink a "present"

    mkdir a "dir"
    put a "dir\\f" (ascii "x")
    equal "directory attribute" attrDirectory ((info a "dir").Attributes &&& attrDirectory)
    status "missing file" nameNotFound (tryOpen a "dir\\none" readData shareAll)
    status "missing parent" pathNotFound (tryOpen a "none\\f" readData shareAll)
    status "wildcard" nameInvalid (send a (openReq "bad*" all shareAll createNew))
    status "file wanted" fileIsADirectory
        (send a { openReq "dir" readData shareAll openExisting with Options = nonDirectoryFile })
    status "directory wanted" notADirectory
        (send a { openReq "dir\\f" readData shareAll openExisting with Options = directoryFile })
    status "no such handle" invalidHandle (send a { req opQuery with Handle = 0xDEAD0000UL })

    let directory = hold a "dir" readData shareAll
    let relative name : Request = { openReq name readData shareAll openExisting with Related = directory }
    let h = (send a (relative "F") |> good "relative open").Handle
    equal "relative open" (info a "\\dir\\f").Id (query a h).Id
    refused "absolute name with a related directory" (send a (relative "\\dir\\f"))
    refused "file as related directory" (send a { relative "f" with Related = h })
    drop a h
    drop a directory

    for path, information in [ "dir\\f", targetExists; "dir\\none", targetMissing ] do
        let request : Request = { openReq path readData shareAll openExisting with Flag = true }
        let reply = send a request |> good "open target directory"
        equal ("target " + path) information reply.Information
        equal "opened the parent" "\\dir" (text (query a reply.Handle).Name)
        drop a reply.Handle

    // The I/O manager's own request, with exact rights, also at the root.
    let targetOpen path access : Request =
        { openReq path 0u (shareRead ||| shareWrite) openExisting with
            Access = access
            Options = openForBackupIntent
            Flag = true }
    let root, dir = (info a "\\").Id, (info a "dir").Id
    for access in [ writeData ||| synchronize; appendData ||| synchronize ] do
        for path, information, parent, name in
            [ "\\dir", targetExists, root, "\\"
              "\\none", targetMissing, root, "\\"
              "none", targetMissing, root, "\\"
              "\\dir\\f", targetExists, dir, "\\dir" ] do
            let reply = send a (targetOpen path access) |> good ("target directory of " + path)
            equal ("target " + path) (information, parent) (reply.Information, reply.Id)
            equal ("directory of " + path) name (text (query a reply.Handle).Name)
            // Backup intent adds no rights to those asked for.
            status "backup intent cannot list" accessDenied (send a { req opEnumerate with Handle = reply.Handle })
            status "backup intent cannot delete" accessDenied (dispose a reply.Handle true)
            drop a reply.Handle
    status "the root has no target directory" nameInvalid (send a (targetOpen "\\" (writeData ||| synchronize)))
    status "target below a missing directory" pathNotFound (send a (targetOpen "\\no\\f" (writeData ||| synchronize)))

// ---- Streams, extended attributes and basic information ----

let alternateStreams () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    put a "f" (ascii "main")
    put a "f:Side" (ascii "stream data")
    let file = hold a "f" readData shareAll
    let request : Request = { openReq ":second" all shareAll createNew with Related = file }
    let h = (send a request |> good "stream of an open file").Handle
    writeAt a h 0UL (ascii "2")
    equal "stream identity" (query a file).Id (query a h).Id
    let name = text (query a h).Name
    equal "stream name" true (name = "\\f:second" || name = "\\f:second:$DATA")
    drop a h
    drop a file
    equal "streams" [ "::$DATA", 4UL; ":Side:$DATA", 11UL; ":second:$DATA", 1UL ]
        (streams a "f")
    sameBytes "explicit default stream" (ascii "main") (load a "f::$DATA")

    // Deleting a stream leaves its file; renaming the file takes streams along.
    unlink a "f:second"
    rename a "f" "g"
    using a "g" writeData (flush a)
    let check client =
        equal "remaining streams" [ "::$DATA", 4UL; ":Side:$DATA", 11UL ]
            (streams client "g")
        sameBytes "main data" (ascii "main") (load client "g")
        sameBytes "stream data" (ascii "stream data") (load client "G:SIDE")
        equal "streams are not files" [ "g" ] (names client "\\")
    check a
    check (full (snd (cold disk)) 1UL)

    // A new file must not inherit the streams of a deleted one.
    unlink a "g"
    put a "g" [||]
    status "stream died with its file" nameNotFound (tryOpen a "g:Side" readData shareAll)

let extendedAttributes () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    let one, two = ("ONE", ascii "first"), ("TWO", pattern 1 300)
    let request : Request = { openReq "f" all shareAll createNew with Data = packEas [ one; two ] }
    let h = (send a request |> good "create with EAs").Handle
    writeAt a h 0UL (ascii "data")
    drop a h
    equal "created EAs" [ one; two ] (easOf a "f")
    using a "f" readEa (fun h ->
        let reply = send a { req opQueryEa with Handle = h; Length = 4 }
        refused "EA buffer too small" reply
        equal "small EA reply is bounded" true (reply.Data.Length <= 4))

    // One update replaces, adds and, with an empty value, removes.
    let changed, added = ("ONE", ascii "changed"), ("ZED", ascii "z")
    setEas a "f" (packEas [ changed; ("TWO", [||]); added ]) |> good "update EAs" |> ignore
    equal "updated EAs" [ changed; added ] (easOf a "f")
    let size = (info a "f").Information
    equal "EA size is that of the packed list" (uint32 (packEas [ changed; added ]).Length) size
    equal "EA size enumerated" [ "f", size ] (entries a "\\" |> List.map (fun (name, entry) -> name, entry.Information))

    // The first entry of each list is good, but nothing may come of it.
    let badOffset = packEas [ ("ONE", ascii "lost"); ("NEW", ascii "lost") ]
    Array.blit (BitConverter.GetBytes 0x1000u) 0 badOffset 0 4
    let badLength = packEas [ ("ONE", ascii "lost"); ("NEW", ascii "lost") ]
    let second = int (BitConverter.ToUInt32(badLength, 0))
    Array.blit (BitConverter.GetBytes 5000us) 0 badLength (second + 6) 2
    for bad in [ badOffset; badLength ] do
        refused "malformed update" (setEas a "f" bad)
        for path, disposition in [ "new", createNew; "f", overwrite; "f", supersede ] do
            refused "open with malformed EAs" (send a { openReq path all shareAll disposition with Data = bad })
        equal "no file from a refused create" [ "f" ] (names a "\\")
        sameBytes "refused overwrite keeps data" (ascii "data") (load a "f")
        equal "refused EAs roll back" [ changed; added ] (easOf a "f")
        equal "EA size kept" size (info a "f").Information

    using a "f" writeData (flush a)
    equal "durable EAs" [ changed; added ] (easOf (full (snd (cold disk)) 1UL) "f")
    let request : Request = { openReq "f" all shareAll overwrite with Data = packEas [ two ] }
    drop a (send a request |> good "overwrite with EAs").Handle
    equal "overwrite replaces EAs" [ two ] (easOf a "f")
    put a "plain" [||]
    equal "no EAs" ([], 0u) (easOf a "plain", (info a "plain").Information)

let basicInformation () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    let born = advance ()
    let request : Request = { openReq "f" all shareAll createNew with Attributes = attrHidden }
    drop a (send a request |> good "create hidden").Handle
    let found = info a "f"
    equal "creation times" (born, born) (found.Creation, found.LastWrite)
    equal "created hidden" attrHidden (found.Attributes &&& (attrHidden ||| attrReadOnly))

    let written = advance ()
    using a "f" writeData (fun h -> writeAt a h 0UL (ascii "x"))
    let found = info a "f"
    equal "write times" (born, written, written) (found.Creation, found.LastWrite, found.Change)

    // Zero fields keep their values.
    let changed = advance ()
    let access, write = born - 5000UL, born - 7000UL
    using a "f" writeAttributes (fun h ->
        let request : Request = { req opSetBasic with Handle = h; LastAccess = access; LastWrite = write }
        send a request |> good "set times" |> ignore)
    // Open for metadata only, so that nothing counts as an access.
    let found = info a "f"
    equal "set times" (born, access, write, changed) (found.Creation, found.LastAccess, found.LastWrite, found.Change)
    equal "attributes kept" attrHidden (found.Attributes &&& (attrHidden ||| attrReadOnly))

    let setAttributes h value =
        send a { req opSetBasic with Handle = h; Attributes = value } |> good "set attributes" |> ignore
    using a "f" (writeData ||| writeAttributes) (fun h ->
        setAttributes h attrReadOnly
        flush a h)
    status "write to read-only file" accessDenied (tryOpen a "f" writeData shareAll)
    let found = info (full (snd (cold disk)) 1UL) "f"
    equal "durable times" (born, write) (found.Creation, found.LastWrite)
    equal "durable attributes" attrReadOnly (found.Attributes &&& (attrHidden ||| attrReadOnly))
    using a "f" writeAttributes (fun h -> setAttributes h attrNormal)
    equal "attributes cleared" 0u ((info a "f").Attributes &&& (attrHidden ||| attrReadOnly))
    drop a (hold a "f" writeData shareAll)

/// A small tree using every feature at once.
let populate client =
    mkdir client "dir"
    mkdir client "dir\\empty"
    put client "dir\\file" (pattern 1 9000)
    put client "dir\\file:side" (ascii "stream")
    put client "zero" [||]
    setEas client "zero" (packEas [ ("EA", ascii "value") ]) |> good "set EA" |> ignore
    link client "dir\\file" "\\alias"

let stability () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    populate a
    advance () |> ignore
    using a "zero" writeData (flush a)
    let before = describe a "\\"
    equal "tree" [ "\\alias"; "\\dir"; "\\dir\\empty"; "\\dir\\file"; "\\zero" ] (List.map (fun fact -> fact.Path) before)
    let disk, volume = cold disk
    let b = full volume 1UL
    equal "cold tree" before (describe b "\\")
    // Identities from before the reopen must not be given out again.
    put b "new" [||]
    let id = (info b "new").Id
    equal "fresh identity" false (List.exists (fun fact -> fact.Identity = id) before)
    unlink b "new"
    using b "zero" writeData (flush b)
    equal "second cold tree" before (describe (full (snd (cold disk)) 1UL) "\\")

// ---- Authority ----

let rights () =
    let _, volume = fresh ()
    let a, reader = full volume 1UL, grant volume 2UL "\\" readOnlyRights
    populate a
    let before = describe a "\\"
    equal "reader sees everything" before (describe reader "\\")
    let reply = send reader (openReq "alias" readData shareAll openIf) |> good "open if, on an existing file"
    equal "opened, not created" wasOpened reply.Information

    // Asking only to read must not smuggle in a change through the disposition.
    let attempts : (string * Request) list =
        [ "write", openReq "alias" writeData shareAll openExisting
          "append", openReq "alias" appendData shareAll openExisting
          "delete", openReq "alias" delete shareAll openExisting
          "create", openReq "new" readData shareAll createNew
          "open if", openReq "new" readData shareAll openIf
          "create stream", openReq "alias:new" readData shareAll createNew
          "create directory", { openReq "new" readData shareAll createNew with Options = directoryFile }
          "overwrite", openReq "alias" readData shareAll overwrite
          "overwrite if", openReq "alias" readData shareAll overwriteIf
          "supersede", openReq "alias" readData shareAll supersede ]
    for what, request in attempts do
        status ("read-only client: " + what) accessDenied (send reader request)
        equal (what + " changed nothing") before (describe a "\\")
    refused "read-only client: delete on close"
        (send reader { openReq "alias" readData shareAll openExisting with Options = deleteOnClose })

    refused "read-only client: link" (send reader { req opLink with Handle = reply.Handle; Name = u16 "new" })

    // A handle has the rights it was opened with, whatever its client may do.
    for client, h in [ reader, reply.Handle; a, hold a "alias" readData shareAll ] do
        let changes : (string * Request) list =
            [ "write", { req opWrite with Data = [| 1uy |] }
              "resize", { req opSetEof with Offset = 1UL }
              "set basic", { req opSetBasic with Attributes = attrHidden }
              "delete", { req opDisposition with Flag = true }
              "rename", { req opRename with Name = u16 "new" }
              "link", { req opLink with Name = u16 "new" }
              "set EA", { req opSetEa with Data = packEas [ ("EA", ascii "x") ] } ]
        for what, request in changes do
            let request : Request = { request with Handle = h }
            status ("read handle: " + what) accessDenied (send client request)
        drop client h
    using a "alias" writeData (fun h -> status "write handle: read" accessDenied (readReply a h 0UL 1))
    equal "rights kept the tree" before (describe a "\\")

/// The security rights are ordinary bits under the ceiling. Holding them is not
/// an error although there are no ACLs, and gives nothing else.
let securityRights () =
    let _, volume = fresh ()
    let a = full volume 1UL
    put a "f" (ascii "data")
    let readControl, writeDac, writeOwner, systemSecurity = 0x20000u, 0x40000u, 0x80000u, 0x01000000u
    let raw access : Request = { openReq "f" 0u shareAll openExisting with Access = access }
    for access in [ all; 0x10000000u; readData ||| writeDac; 0x80000000u ||| writeDac ||| writeOwner ] do
        let h = (send a (raw access) |> good (sprintf "open with %08X" access)).Handle
        sameBytes "readable" (ascii "data") (readAt a h 0UL 10)
        drop a h
    let h = (send a (raw (readControl ||| writeDac ||| writeOwner ||| synchronize)) |> good "security rights alone").Handle
    status "security rights do not read" accessDenied (readReply a h 0UL 4)
    status "security rights do not write" accessDenied (writeReply a h 0UL (ascii "x"))
    status "security rights do not delete" accessDenied (dispose a h true)
    equal "attributes are not disclosed" 0u (query a h).Attributes
    drop a h
    status "system security needs a privilege" 0xC0000061u (send a (raw (readData ||| systemSecurity)))
    // Never trimmed to fit: the caller learns that it did not get them.
    let narrow = grant volume 2UL "\\" (all &&& ~~~(writeDac ||| writeOwner))
    status "security right above the ceiling" accessDenied (send narrow (raw (readData ||| writeDac)))
    status "full access above the ceiling" accessDenied (send narrow (raw all))

let scopes () =
    let _, volume = fresh ()
    let root = full volume 1UL
    for path in [ "A"; "A\\sub"; "B" ] do mkdir root path
    put root "A\\own" (ascii "mine")
    put root "B\\secret" (ascii "hidden")
    let refuseGrant what holder generation path =
        match NtFileService.grant volume holder generation (fun () -> true) (u16 path) all with
        | Ok _ -> failwithf "%s: unexpectedly granted" what
        | Error _ -> ()
    refuseGrant "zero holder" 0UL 1UL "\\A"
    refuseGrant "zero generation" 9UL 0UL "\\A"
    refuseGrant "missing directory" 9UL 1UL "\\missing"
    refuseGrant "file as root" 9UL 1UL "\\A\\own"

    let a, b = grant volume 2UL "\\A" all, grant volume 3UL "\\B" all
    let before = describe root "\\"
    equal "scope contents" [ "own"; "sub" ] (names a "\\")
    let own, sub = hold a "own" all shareAll, hold a "sub" all shareAll
    equal "names start at the scope" "\\own" (text (query a own).Name)
    status "sibling is not there" pathNotFound (tryOpen a "\\B\\secret" readData shareAll)
    let secret = (info b "secret").Id
    for related, path in
        [ 0UL, "..\\B\\secret"; 0UL, "\\..\\B\\secret"; 0UL, "sub\\..\\..\\B\\secret"
          sub, "..\\own"; sub, "..\\..\\B\\secret" ] do
        refused ("traversal " + path) (send a { openReq path readData shareAll openExisting with Related = related })
    for related in [ 0UL; sub ] do
        let request : Request =
            { openReq "" readData shareAll openExisting with
                Name = BitConverter.GetBytes secret
                Related = related
                Options = openByFileId ||| nonDirectoryFile }
        refused "open by id" (send a request)

    // Numbers may repeat between clients, so pick one which a does not hold.
    let foreign path =
        let rec next tries =
            if tries = 0 then failwith "no foreign handle to try"
            let h = hold b path all shareAll
            if h = own || h = sub then next (tries - 1) else h
        next 8
    let secretFile, otherRoot = foreign "secret", foreign "\\"
    status "read another client's handle" invalidHandle (readReply a secretFile 0UL 10)
    status "write another client's handle" invalidHandle (writeReply a secretFile 0UL (ascii "x"))
    for op in [ opQuery; opStreams; opEnumerate ] do
        let reply = send a { req op with Handle = secretFile }
        status "query another client's handle" invalidHandle reply
        equal "nothing told of another client's file" (0, 0, 0UL) (reply.Name.Length, reply.Data.Length, reply.Id)
    status "duplicate another client's handle" invalidHandle (send a { req opDuplicate with Handle = secretFile })
    status "close another client's handle" invalidHandle (send a { req opClose with Handle = secretFile })
    status "open under another client's directory" invalidHandle
        (send a { openReq "secret" readData shareAll openExisting with Related = otherRoot })
    for op in [ opLink; opRename ] do
        for related, path in [ otherRoot, "stolen"; 0UL, "\\B\\stolen"; 0UL, "..\\B\\stolen"; sub, "..\\..\\B\\stolen" ] do
            refused "move or link out of the scope"
                (send a { req op with Handle = own; Related = related; Name = u16 path })
    sameBytes "owner's handle is unharmed" (ascii "hidden") (readAt b secretFile 0UL 10)
    equal "escapes changed nothing" before (describe root "\\")

    // Detached files, and files moved from above, tell only of the scope.
    mkdir a "sub\\gone"
    put a "sub\\gone\\f" (ascii "x")
    put a "top" (ascii "x")
    let deep = hold a "sub\\gone\\f" (readData ||| delete) shareAll
    let top = hold a "top" (readData ||| delete) shareAll
    let moved = hold a "sub\\gone" readData shareAll
    let nameOf h = text (query a h).Name
    unlink root "A\\top"
    equal "doomed name" (true, "\\top") ((query a top).Pending, nameOf top)
    put root "A\\fresh" (ascii "y")
    moveReply opRename root "A\\fresh" "A\\sub\\gone\\f" true |> good "replace from above" |> ignore
    equal "detached name" ("\\sub\\gone\\f", 0u) (nameOf deep, (query a deep).Links)
    rename root "A\\sub\\gone" "A\\went"
    equal "names moved from above" [ "\\went\\f"; "\\went" ] [ nameOf deep; nameOf moved ]
    drop a moved
    unlink root "A\\went\\f"
    unlink root "A\\went"
    equal "no name once its directory is gone" "" (nameOf deep)
    drop a deep
    drop a top
    equal "nothing is left of them" [ "own"; "sub" ] (names a "\\")
    equal "nor below" [] (names a "sub")

    // Both scopes are the same volume: a change shows, and conflicts, above.
    writeAt a own 0UL (ascii "M")
    sameBytes "change seen from above" (ascii "Mine") (load root "A\\own")
    status "conflict seen from above" sharingViolation (tryOpen root "A\\own" readData shareNone)

let revocation () =
    let _, volume = fresh ()
    let sibling = full volume 1UL
    put sibling "f" (ascii "data")
    let live = ref true
    let generation number = NtFileService.grant volume 7UL number (fun () -> live.Value) (u16 "\\") all |> granted "generation"
    let old = generation 1UL
    let h = hold old "f" (readData ||| writeData) shareNone
    let dead what =
        refused (what + " read") (readReply old h 0UL 4)
        refused (what + " write") (writeReply old h 0UL (ascii "x"))
        refused (what + " open") (tryOpen old "f" 0u shareAll)
        refused (what + " create") (send old (openReq "new" all shareAll createNew))
        refused (what + " space") (send old (req opSpace))
    live.Value <- false
    dead "expired"
    NtFileService.revoke old
    NtFileService.revoke old
    // Revocation ends the sharing of every open it had.
    drop sibling (hold sibling "f" all shareNone)

    live.Value <- true
    let replacement = generation 2UL
    status "handle from an old generation" invalidHandle (readReply replacement h 0UL 4)
    let next = hold replacement "f" (readData ||| writeData) shareAll
    dead "replaced"
    // Late cleanup of the old generation must not touch the new one.
    NtFileService.revoke old
    sameBytes "replacement works" (ascii "data") (readAt replacement next 0UL 10)
    NtFileService.revoke replacement
    refused "revoked while live" (readReply replacement next 0UL 4)
    equal "sibling survives" [ "f" ] (names sibling "\\")
    sameBytes "data survives" (ascii "data") (load sibling "f")

// ---- Allocation and stream names ----

let allocation () =
    let disk, volume = fresh ()
    let a = full volume 1UL
    let far = 5UL <<< 30
    mkdir a "dir"
    put a "big" (pattern 1 4097)
    put a "big:hole" [||]
    // Only sparse streams report what is really stored.
    using a "big:hole" writeData (fun h ->
        setSparse a h true
        setEof a h far)
    let h = hold a "big" (readData ||| writeData) shareAll
    setSparse a h true
    writeAt a h far (ascii "tail")
    setEof a h (far + (1UL <<< 30))
    let check client =
        let opened = tryOpen client "big" readData shareAll |> good "open sparse"
        let stream index : string * uint64 * uint64 =
            let reply = send client { req opStreams with Handle = opened.Handle; Offset = index } |> good "stream"
            text reply.Name, reply.Size, reply.Allocation
        // Two extents at the start and one beyond 4 GiB, of a page each.
        equal "open allocation" 12288UL opened.Allocation
        let found = query client opened.Handle
        equal "query allocation" (far + (1UL <<< 30), 12288UL) (found.Size, found.Allocation)
        equal "default stream allocation" ("::$DATA", far + (1UL <<< 30), 12288UL) (stream 0UL)
        equal "hole allocation" (":hole:$DATA", far, 0UL) (stream 1UL)
        drop client opened.Handle
        equal "query hole allocation" 0UL (info client "big:hole").Allocation
        equal "directory allocation" 0UL (info client "dir").Allocation
        equal "enumerated allocation" [ "big", 12288UL; "dir", 0UL ]
            (entries client "\\" |> List.map (fun (name, entry) -> name, entry.Allocation))
    check a
    flush a h
    check (full (snd (cold disk)) 1UL)
    setEof a h 1000UL
    equal "allocation after truncation" 4096UL (query a h).Allocation
    drop a h

let sizesOf client h : uint64 * uint64 =
    let found = query client h
    found.Size, found.Allocation

/// FileAllocationInformation. Windows gave cow_oracle the same file sizes.
let preallocation () =
    let _, volume = fresh ()
    let a = full volume 1UL
    let diskFull = 0xC000007Fu
    let h = create a "f"
    let expect what expected = equal what expected (sizesOf a h)
    expect "new file" (0UL, 0UL)
    setEof a h 1234UL
    expect "growth without data" (1234UL, 4096UL)
    allocate a h 65536UL
    expect "grown" (1234UL, 65536UL)
    allocate a h 100UL
    expect "shrunk to one cluster" (1234UL, 4096UL)
    let before = query a h
    advance () |> ignore
    for size in [ 1UL; 100UL; 4096UL ] do allocate a h size
    equal "the same allocation changes nothing" before (query a h)

    // Below the end it truncates, to whole clusters, and what comes back is zero.
    let old = pattern 1 70000
    writeAt a h 0UL old
    expect "written" (70000UL, 73728UL)
    equal "size replied" 8192UL (allocateReply a h 5000UL |> good "truncate").Size
    expect "truncated" (8192UL, 8192UL)
    allocate a h 131072UL
    setEof a h 70000UL
    expect "growth within the allocation" (70000UL, 131072UL)
    sameBytes "nothing old is exposed" (Array.append (Array.take 8192 old) (Array.zeroCreate 61808)) (readAt a h 0UL 70000)
    setEof a h 10UL
    expect "end of file gives up the rest" (10UL, 4096UL)
    allocate a h 0UL
    expect "nothing" (0UL, 0UL)

    // A refusal, for rights or for size, changes nothing.
    setEof a h 10UL
    allocate a h 65536UL
    for what, access in
        [ "read", readData; "append", appendData; "attributes", writeAttributes; "all others", all &&& ~~~writeData ] do
        using a "f" access (fun h ->
            for size in [ 0UL; 65536UL; 131072UL ] do
                status ("allocation with " + what) accessDenied (allocateReply a h size))
    mkdir a "dir"
    using a "dir" all (fun h -> refused "allocation of a directory" (allocateReply a h 4096UL))
    let limit = uint64 Int64.MaxValue
    for size in [ limit - 4094UL; limit; limit + 1UL; UInt64.MaxValue - 4095UL; UInt64.MaxValue ] do
        status "unrepresentable allocation" 0xC000000Du (allocateReply a h size)
    for size in [ 1UL <<< 40; limit - 4095UL ] do status "more than is free" diskFull (allocateReply a h size)
    let setAttributes value =
        send a { req opSetBasic with Handle = h; Attributes = value } |> good "set attributes" |> ignore
    setAttributes attrReadOnly
    status "read-only file" accessDenied (tryOpen a "f" writeData shareAll)
    setAttributes attrNormal
    expect "refusals change nothing" (10UL, 65536UL)

    // A client which dies as its transaction ends takes all of it back.
    writeAt a h 0UL old
    let calls = ref -1
    let live () =
        if calls.Value > 0 then calls.Value <- calls.Value - 1
        calls.Value <> 0
    for size in [ 4096UL; 131072UL ] do
        calls.Value <- -1
        let dying = NtFileService.grant volume 9UL 1UL live (u16 "\\") all |> granted "dying client"
        let handle = hold dying "f" writeData shareAll
        // Alive when the request arrives, but not when it would commit.
        calls.Value <- 2
        refused "allocation by a dying client" (allocateReply dying handle size)
        expect "rolled back" (70000UL, 73728UL)
        sameBytes "data rolled back" old (readAt a h 0UL 70000)
    drop a h

/// Each stream has its own allocation, which every reply reports alike, and which
/// lasts through renames and remounts, but not longer than its stream.
let lastingAllocation () =
    let disk = Disk(Map.empty)
    let cow = CowFs.format disk.Device |> scoped "format"
    let a = full (mount cow) 1UL
    put a "f" (ascii "data")
    put a "f:s" (ascii "s")
    let h, s = hold a "f" (readData ||| writeData) shareAll, hold a "f:s" (writeData ||| delete) shareAll
    allocate a h 65536UL
    allocate a s 32768UL
    rename a "f" "g"
    send a { req opRename with Handle = s; Name = u16 ":t" } |> good "rename stream" |> ignore
    let check client =
        let opened = tryOpen client "g" readData shareAll |> good "open"
        equal "opened" (4UL, 65536UL) (opened.Size, opened.Allocation)
        equal "queried" (4UL, 65536UL) (sizesOf client opened.Handle)
        let stream index : string * uint64 * uint64 =
            let reply = send client { req opStreams with Handle = opened.Handle; Offset = index } |> good "stream"
            text reply.Name, reply.Size, reply.Allocation
        equal "default stream" ("::$DATA", 4UL, 65536UL) (stream 0UL)
        equal "named stream" (":t:$DATA", 1UL, 32768UL) (stream 1UL)
        drop client opened.Handle
        equal "named stream queried" (1UL, 32768UL) (using client "g:t" 0u (sizesOf client))
        equal "enumerated" [ "g", 65536UL ]
            (entries client "\\" |> List.map (fun (name, entry) -> name, entry.Allocation))
    check a
    flush a h
    check (full (snd (cold disk)) 1UL)

    // The record of a deleted stream goes with the next change.
    dispose a s true |> good "delete stream" |> ignore
    drop a s
    put a "g:u" [||]
    using a "g:u" writeData (fun u -> allocate a u 8192UL)
    equal "new stream" (0UL, 8192UL) (using a "g:u" 0u (sizesOf a))
    let id = int64 (query a h).Id
    match CowFs.atomic cow false (fun tx -> CowFs.getMeta tx id 0x52) with
    | Ok (Some raw) -> equal "only live streams are recorded" 32 raw.Length
    | other -> failwithf "allocation record: %A" other
    for path in [ "g:u"; "g" ] do
        let reply = send a (openReq path (readData ||| writeData) shareAll overwrite) |> good ("overwrite " + path)
        equal ("overwritten " + path) (0UL, 0UL) (reply.Size, reply.Allocation)
        drop a reply.Handle

    // A sparse stream has what it uses: nothing is set aside, and no hole filled.
    let expect what expected = equal what expected (sizesOf a h)
    writeAt a h 0UL (ascii "x")
    allocate a h 65536UL
    setSparse a h true
    expect "marking ends preallocation" (1UL, 4096UL)
    allocate a h (1UL <<< 40)
    expect "sparse, grown" (1UL, 4096UL)
    setEof a h (1UL <<< 32)
    expect "hole" (1UL <<< 32, 4096UL)
    allocate a h 5000UL
    expect "sparse, truncated" (8192UL, 4096UL)
    setSparse a h false
    expect "dense again" (8192UL, 8192UL)
    drop a h

/// NumberOfLinks leaves out each link whose deletion is pending, once.
let pendingLinks () =
    let _, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let linksOf client h : uint32 * bool =
        let found = query client h
        found.Links, found.Pending
    let mark h flag = dispose a h flag |> good "disposition" |> ignore
    put a "one" (ascii "data")
    link a "one" "two"
    let one, two = hold a "one" delete shareAll, hold a "two" delete shareAll
    let sibling, other = hold b "one" readData shareAll, hold b "two" readData shareAll
    let expect what links first second =
        for client, h, pending in [ a, one, first; b, sibling, first; a, two, second; b, other, second ] do
            equal what (links, pending) (linksOf client h)
    expect "nothing pending" 2u false false
    mark one true
    mark one true
    expect "one link with two opens" 1u true false
    equal "seen by a new open" 1u (info b "two").Links
    mark two true
    expect "both links" 0u true true
    mark one false
    expect "one restored" 1u false true
    mark two false
    expect "both restored" 2u false false

    // The first cleanup counts the link no further, nor does the last, which
    // really removes it.
    mark one true
    drop a one
    equal "after the first cleanup" (1u, true) (linksOf b sibling)
    equal "the other link meanwhile" (1u, false) (linksOf b other)
    drop b sibling
    equal "after the last cleanup" (1u, false) (linksOf b other)
    mark two true
    drop a two
    equal "the last link" (0u, true) (linksOf b other)
    drop b other

    // A handle whose own link is gone still counts the others.
    put a "x" (ascii "x")
    put a "y" (ascii "y")
    link a "y" "z"
    let detached = hold b "y" readData shareAll
    moveReply opRename a "x" "y" true |> good "replace" |> ignore
    equal "detached" (1u, false) (linksOf b detached)
    using a "z" delete (fun z ->
        mark z true
        equal "detached, the other pending" (0u, false) (linksOf b detached))
    equal "detached, the other gone" (0u, false) (linksOf b detached)
    drop b detached

    // A stream is not a link, but its handles hold the link they were opened by.
    put a "s" (ascii "s")
    put a "s:n" (ascii "n")
    let main, stream = hold a "s" delete shareAll, hold a "s:n" delete shareAll
    mark stream true
    equal "stream pending" (1u, true) (linksOf a stream)
    equal "its file is not" (1u, false) (linksOf a main)
    mark main true
    for h in [ stream; main ] do equal "file pending" (0u, true) (linksOf a h)
    drop a stream
    drop a main

    // Delete on close is pending only once its handle is cleaned up.
    let closing = (send a (temporary "t") |> good "temporary").Handle
    let sibling = hold b "t" readData shareAll
    equal "before delete on close" (1u, false) (linksOf a closing)
    drop a closing
    equal "after delete on close" (0u, true) (linksOf b sibling)
    drop b sibling
    mkdir a "d"
    using a "d" delete (fun d ->
        mark d true
        equal "directory" (0u, true) (linksOf a d))

let streamRenames () =
    let disk, volume = fresh ()
    let a, b = full volume 1UL, full volume 2UL
    let fileDeleted = 0xC0000123u
    let move client h target replace : Reply =
        send client { req opRename with Handle = h; Name = u16 target; Flag = replace }
    let nameOf client h = text (query client h).Name
    let main = "::$DATA", 4UL
    put a "f" (ascii "base")
    link a "f" "g"
    put a "f:One" (ascii "one")
    let one, linked = hold a "f:one" all shareAll, hold b "g:one" readData shareAll

    // Only a stream name of the same file will do.
    for target in [ "plain"; "f:new"; "g:new"; "\\f:new"; "\\:new"; "::$DATA"; ":"; ""; ":new:$INDEX"; ":a\\b" ] do
        for replace in [ false; true ] do
            refused ("stream rename to " + target) (move a one target replace)
    using a "f" all (fun h ->
        refused "related stream rename" (send a { req opRename with Handle = one; Related = h; Name = u16 ":new" })
        refused "default stream to a named one" (move a h ":new" false))
    refused "stream hard link" (send a { req opLink with Handle = one; Name = u16 ":new" })
    status "stream rename without delete access" accessDenied (move b linked ":new" false)
    let narrow = grant volume 3UL "\\" (readData ||| readAttributes ||| delete ||| synchronize)
    using narrow "f:one" delete (fun h ->
        status "stream rename without write authority" accessDenied (move narrow h ":new" false))
    equal "refusals changed nothing" [ main; ":One:$DATA", 3UL ] (streams a "f")

    let before = info a "f"
    let changed = advance ()
    move a one ":Two" false |> good "stream rename" |> ignore
    let after = info a "f"
    equal "stream rename times" (before.Id, before.LastWrite, changed) (after.Id, after.LastWrite, after.Change)
    equal "open stream names follow" [ "\\f:Two"; "\\g:Two" ] [ nameOf a one; nameOf b linked ]
    status "old stream name" nameNotFound (tryOpen a "f:one" 0u shareAll)
    move a one ":TWO:$DATA" false |> good "case-only stream rename" |> ignore
    equal "case-only stream name" [ main; ":TWO:$DATA", 3UL ] (streams b "g")
    equal "case-only open names" [ "\\f:TWO"; "\\g:TWO" ] [ nameOf a one; nameOf b linked ]

    put a "f:Other" (ascii "other")
    status "stream collision" nameCollision (move a one ":other" false)
    let guard = hold b "f:other" readData (shareRead ||| shareWrite)
    status "stream target not sharing delete" sharingViolation (move a one ":other" true)
    drop b guard
    let doomed = hold b "f:other" delete shareAll
    dispose b doomed true |> good "mark stream" |> ignore
    status "stream target pending" deletePending (move a one ":other" true)
    dispose b doomed false |> good "unmark stream" |> ignore
    drop b doomed
    equal "failed replacements changed nothing" [ main; ":Other:$DATA", 5UL; ":TWO:$DATA", 3UL ] (streams a "f")

    // Neither old handle can reach the replacement, not even by delete on close.
    let old = hold b "g:other" all shareAll
    let request : Request =
        { openReq "f:other" (readData ||| delete) shareAll openExisting with Options = deleteOnClose }
    let closing = (send b request |> good "delete stream on close").Handle
    let changed = advance ()
    move a one ":other" true |> good "replace stream" |> ignore
    equal "stream replacement time" changed (info a "f").Change
    sameBytes "detached stream" (ascii "other") (readAt b old 0UL 10)
    writeAt b old 0UL (ascii "OTHER")
    sameBytes "detached stream keeps its data" (ascii "OTHER") (readAt b closing 0UL 10)
    status "delete detached stream" fileDeleted (dispose b old true)
    status "rename detached stream" fileDeleted (move b old ":other" true)
    drop b closing
    drop b old
    let check client =
        equal "files" [ "f"; "g" ] (names client "\\")
        equal "replaced streams" [ main; ":other:$DATA", 3UL ] (streams client "g")
        sameBytes "replacement stream" (ascii "one") (load client "f:other")
        for path in [ "f"; "g" ] do sameBytes "base data" (ascii "base") (load client path)
        equal "links" 2u (info client "f").Links
    check a
    flush a one
    check (full (snd (cold disk)) 1UL)

    // A deletion follows the stream to its new name.
    let h = (send a (temporary "f:temp") |> good "temporary stream").Handle
    move a h ":renamed" false |> good "rename temporary stream" |> ignore
    equal "temporary stream renamed" true (exists a "f:renamed")
    drop a h
    check a
    dispose a one true |> good "mark renamed stream" |> ignore
    status "rename a doomed stream" deletePending (move a one ":late" false)
    drop a one
    equal "deletion waits for the other link" true (query b linked).Pending
    drop b linked
    equal "renamed stream deleted" [ main ] (streams a "f")
    sameBytes "base data remains" (ascii "base") (load a "g")

    mkdir a "dir"
    put a "dir:s" (ascii "x")
    using a "dir:s" all (fun h ->
        move a h ":t" false |> good "rename directory stream" |> ignore
        equal "directory stream name" "\\dir:t" (nameOf a h))
    equal "directory streams" [ ":t:$DATA", 1UL ] (streams a "dir")

for name, test in
    [ "sharing", sharing
      "duplicate handles", duplicates
      "data", data
      "sparse files", sparse
      "deletion", deletion
      "delete on close intent", deleteOnCloseIntent
      "replacement and orphans", replacement
      "hard links", hardLinks
      "link rights", linkRights
      "renaming", renaming
      "bare targets", bareTargets
      "opens", opens
      "streams", alternateStreams
      "extended attributes", extendedAttributes
      "basic information", basicInformation
      "cold stability", stability
      "rights", rights
      "security rights", securityRights
      "scopes", scopes
      "revocation", revocation
      "allocation", allocation
      "preallocation", preallocation
      "lasting allocation", lastingAllocation
      "pending links", pendingLinks
      "stream renames", streamRenames ] do
    test ()
    printfn "ok %s" name
printfn "NtFileService: PASS"

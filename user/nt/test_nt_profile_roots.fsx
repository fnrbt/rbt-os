// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_profile_roots.fsx
//
// The four private roots of a profile volume: how they are made, migrated, granted
// and refused, on a RAM disk which counts writes and can fail any of them. Then the same
// for the applications which share a machine. The IPC bindings, bindMachine among them,
// and the hypervisor port need the OS, and are not covered here.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "NtFileNames.fs" "NtFileService.fs" "NtFileWire.fs" "NtFileVolume.fs"

open System
open System.Buffers.Binary
open System.Text

let equal what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    equal (what + ", length") expected.Length actual.Length
    match Seq.tryFindIndex id (Seq.map2 (<>) expected actual) with
    | Some i -> failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]
    | None -> ()

let scoped what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: %A" what e

let good what (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: %A" what e

let run name test =
    test ()
    printfn "%s PASS" name

let u16 (s: string) : byte[] = Encoding.Unicode.GetBytes s
let ascii (s: string) : byte[] = Encoding.ASCII.GetBytes s
let text (b: byte[]) : string = Encoding.Unicode.GetString b

/// Never zero, so that a hole cannot pass for data.
let pattern (seed: int) (length: int) : byte[] = Array.init length (fun i -> byte (1 + (seed * 37 + i) % 251))

// ============================================================================
// Disks
// ============================================================================

let blockBytes = 4096
let diskBlocks = 1024L

type Disk(image: Map<int64, byte[]>, blocks: int64, writable: bool) =
    let mutable content = image
    /// Writes and flushes still allowed; negative means no limit.
    member val Fuel = -1 with get, set
    member val Writes = 0 with get, set
    member val Live = true with get, set
    member _.Image = content
    member private d.Step (action: unit -> unit) : Result<unit, BlockClient.BlockError> =
        if not d.Live then Error BlockClient.Revoked
        elif d.Fuel = 0 then Error BlockClient.IoError
        else
            if d.Fuel > 0 then d.Fuel <- d.Fuel - 1
            action ()
            Ok ()
    member d.Device : BlockClient.Device =
        { Capacity = blocks
          BlockSize = blockBytes
          Writable = writable
          IsLive = fun () -> d.Live
          Read = fun index data ->
              if not d.Live then Error BlockClient.Revoked
              else
                  match Map.tryFind index content with
                  | Some block -> Array.blit block 0 data 0 blockBytes
                  | None -> Array.fill data 0 blockBytes 0uy
                  Ok ()
          Write = fun index data ->
              d.Step (fun () ->
                  d.Writes <- d.Writes + 1
                  content <- Map.add index (Array.copy data) content)
          Flush = fun () -> d.Step (fun () -> ()) }

let blank () = Disk(Map.empty, diskBlocks, true)
/// The same media after a restart.
let restart (disk: Disk) = Disk(disk.Image, diskBlocks, true)

// ============================================================================
// Volumes and clients
// ============================================================================

let mutable clock = 133000000000000000UL
let now () : uint64 =
    clock <- clock + 10000UL
    clock

type Roots = (NtFileService.Volume * byte[])[]

let allRights = 0x001F01FFu
let nameNotFound = 0xC0000034u
let invalidHandle = 0xC0000008u
let dismounted = 0xC000026Eu

let mount what (disk: Disk) (fresh: bool) : Roots * (unit -> unit) =
    match NtFileVolume.mountProfile disk.Device fresh now with
    | Some mounted -> mounted
    | None -> failwithf "%s: mountProfile returned None" what

let mountView what (view: CowFs.Volume) : Roots =
    match NtFileVolume.mountRoots view now with
    | Some roots -> roots
    | None -> failwithf "%s: mountRoots returned None" what

/// Refused, without one write to the media.
let refuseMount what (disk: Disk) (fresh: bool) =
    let writes = disk.Writes
    equal (what + ", refused") true (Option.isNone (NtFileVolume.mountProfile disk.Device fresh now))
    equal (what + ", writes") writes disk.Writes

let mutable generation = 0UL
let grantLive what (roots: Roots) index (live: unit -> bool) : NtFileService.Client =
    let volume, path = roots.[index]
    generation <- generation + 1UL
    match NtFileService.grant volume 7UL generation live path allRights with
    | Ok client -> client
    | Error status -> failwithf "%s: grant %d failed with %08X" what index status

let grant what roots index = grantLive what roots index (fun () -> true)

let openRequest (path: string) (disposition: uint32) : NtFileService.Request =
    { NtFileService.request 1 with
        Name = u16 path; Access = 0x0012019Fu; Share = 7u; Disposition = disposition; Options = 64u }

let tryOpen client path disposition : NtFileService.Reply =
    NtFileService.dispatch client (openRequest path disposition)

let succeed what (reply: NtFileService.Reply) : NtFileService.Reply =
    if reply.Status <> 0u then failwithf "%s: status %08X" what reply.Status
    reply

let refusedWith what (status: uint32) (reply: NtFileService.Reply) = equal what status reply.Status

let closeFile what client (handle: uint64) =
    let request : NtFileService.Request = { NtFileService.request 13 with Handle = handle }
    NtFileService.dispatch client request |> succeed (what + ", close") |> ignore

let readHandle client (handle: uint64) (length: int) : NtFileService.Reply =
    let request : NtFileService.Request = { NtFileService.request 3 with Handle = handle; Length = length }
    NtFileService.dispatch client request

/// Create the file, or replace the start of an old one.
let save what client path (data: byte[]) =
    let handle = (tryOpen client path 3u |> succeed (what + ", create")).Handle
    let request : NtFileService.Request = { NtFileService.request 4 with Handle = handle; Data = data }
    NtFileService.dispatch client request |> succeed (what + ", write") |> ignore
    closeFile what client handle

let expectFile what client path (expected: byte[]) =
    let handle = (tryOpen client path 1u |> succeed (what + ", open")).Handle
    let reply = readHandle client handle (expected.Length + 1) |> succeed (what + ", read")
    sameBytes what expected reply.Data
    closeFile what client handle

let expectAbsent what client path = refusedWith (what + ", absent") nameNotFound (tryOpen client path 1u)

// ============================================================================
// CowFs, as a host tool sees it
// ============================================================================

let read volume body = CowFs.atomic volume false body
let edit volume body = CowFs.atomic volume true body

let layoutTag = 0x50
let layoutMark : byte[] = Array.append (ascii "NTROOTS") [| 1uy |]
let rootNames = [| "W"; "D"; "P"; "Hives" |]

let openCow what (disk: Disk) : CowFs.Volume = CowFs.openVolume disk.Device |> scoped (what + ", open")

let find what volume (path: string list) : CowFs.ObjectInfo =
    read volume (fun tx ->
        let rec walk (id: int64) (rest: string list) : Result<CowFs.ObjectInfo, VfsScope.ScopeError> =
            match rest with
            | [] -> CowFs.info tx id
            | name :: tail ->
                match CowFs.lookupEntry tx id (u16 name) NtFileNames.fold with
                | Error e -> Error e
                | Ok None -> failwithf "%s: %s is missing" what name
                | Ok (Some entry) ->
                    // The spelling must survive as well.
                    equal (what + ", spelling") name (text entry.Name)
                    walk entry.Info.Id tail
        walk CowFs.rootId path)
    |> good what

let names what volume (id: int64) : string[] =
    read volume (fun tx -> CowFs.entries tx id)
    |> good what
    |> Array.map (fun (entry: CowFs.Entry) -> text entry.Name)
    |> Array.sort

let create what volume (parent: int64) (name: string) (folder: bool) : int64 =
    (edit volume (fun tx -> CowFs.createObject tx parent (u16 name) NtFileNames.fold folder) |> good what).Id

let link what volume (file: int64) (parent: int64) (name: string) =
    edit volume (fun tx -> CowFs.linkObject tx file parent (u16 name) NtFileNames.fold false) |> good what

let unlink what volume (parent: int64) (name: string) =
    edit volume (fun tx -> CowFs.unlinkEntry tx parent (u16 name) NtFileNames.fold) |> good what

let write what volume (stream: int64) (offset: int64) (data: byte[]) =
    edit volume (fun tx -> CowFs.writeStream tx stream offset data) |> good what

let content what volume (stream: int64) (length: int) : byte[] =
    read volume (fun tx -> CowFs.readStream tx stream 0L length) |> good what

let getMeta what volume (id: int64) tag : byte[] option = read volume (fun tx -> CowFs.getMeta tx id tag) |> good what
let setMeta what volume (id: int64) tag value = edit volume (fun tx -> CowFs.setMeta tx id tag value) |> good what

let expectLayout what volume =
    equal (what + ", root entries") (Array.sort rootNames) (names what volume CowFs.rootId)
    for name in rootNames do equal (what + ", is a directory") true (find what volume [ name ]).Directory
    equal (what + ", marker") (Some layoutMark) (getMeta what volume CowFs.rootId layoutTag)

// ============================================================================
// An older volume, whose root was what is now W
// ============================================================================

let oldBasic : byte[] = Array.append [| 2uy; 0uy; 0uy; 0uy |] (pattern 9 32)
let oldEas : byte[] = pattern 10 24
let streamLength = 400000
let streamData : byte[] =
    let data = Array.zeroCreate<byte> streamLength
    Array.blit (pattern 11 5000) 0 data 0 5000
    Array.blit (pattern 12 100) 0 data 300000 100
    data

type Old = { Shared: int64; Folder: int64; Plain: int64; Stream: int64 }

/// Its entries use every name of the new layout, in several spellings, and also the
/// first spare name of the migration. One file has three links.
let populate what (cow: CowFs.Volume) : Old =
    let root = CowFs.rootId
    let folder = create what cow root "W" true
    let plain = create what cow root "d" false
    write what cow plain 0L (pattern 1 9000)
    let shared = create what cow root "P" false
    write what cow shared 0L (pattern 2 700)
    link what cow shared root "other name"
    link what cow shared folder "inner"
    create what cow root "HIVES" true |> ignore
    let spare = create what cow root "$AAAAAAAA" false
    write what cow spare 0L (pattern 3 10)
    setMeta what cow root 0x4E (Some oldBasic)
    setMeta what cow root 0x4F (Some oldEas)
    let stream = (edit cow (fun tx -> CowFs.createStream tx root (u16 "notes") NtFileNames.fold) |> good what).Id
    write what cow stream 0L (pattern 11 5000)
    write what cow stream 300000L (pattern 12 100)
    edit cow (fun tx -> CowFs.resizeStream tx stream (int64 streamLength)) |> good what
    { Shared = shared; Folder = folder; Plain = plain; Stream = stream }

let oldNames = Array.sort [| "W"; "d"; "P"; "other name"; "HIVES"; "$AAAAAAAA" |]

let oldDisk () : Disk * Old =
    let disk = blank ()
    let cow = CowFs.format disk.Device |> scoped "old format"
    let old = populate "populate" cow
    CowFs.close cow
    disk, old

/// The old contents are below home, with the same ids, links, data and metadata.
let expectOld what (cow: CowFs.Volume) (home: string list) (old: Old) =
    let at = find what cow home
    equal (what + ", old entries") oldNames (names what cow at.Id)
    equal (what + ", folder id") old.Folder (find what cow (home @ [ "W" ])).Id
    equal (what + ", plain id") old.Plain (find what cow (home @ [ "d" ])).Id
    for path in [ [ "P" ]; [ "other name" ]; [ "W"; "inner" ] ] do
        let info = find what cow (home @ path)
        equal (what + ", linked id") old.Shared info.Id
        equal (what + ", link count") 3 info.Links
    sameBytes (what + ", plain") (pattern 1 9000) (content what cow old.Plain 10000)
    sameBytes (what + ", shared") (pattern 2 700) (content what cow old.Shared 1000)
    let spare = find what cow (home @ [ "$AAAAAAAA" ])
    sameBytes (what + ", spare") (pattern 3 10) (content what cow spare.Id 100)
    equal (what + ", basic") (Some oldBasic) (getMeta what cow at.Id 0x4E)
    equal (what + ", EAs") (Some oldEas) (getMeta what cow at.Id 0x4F)
    let streams = read cow (fun tx -> CowFs.streams tx at.Id) |> good what
    equal (what + ", stream names") [| "notes" |] (streams |> Array.map (fun (s: CowFs.StreamInfo) -> text s.Name))
    sameBytes (what + ", stream") streamData (content what cow streams.[0].Id (streamLength + 1))
    let pages = read cow (fun tx -> CowFs.allocation tx streams.[0].Id) |> good what
    equal (what + ", stream holes") (3L * int64 blockBytes) pages

let expectMigrated what cow old =
    expectLayout what cow
    expectOld what cow [ "W" ] old
    for name in [ "D"; "P"; "Hives" ] do
        equal (what + ", new root is empty") [||] (names what cow (find what cow [ name ]).Id)
    equal (what + ", root basic") None (getMeta what cow CowFs.rootId 0x4E)
    equal (what + ", root EAs") None (getMeta what cow CowFs.rootId 0x4F)
    equal (what + ", root streams") 0 (read cow (fun tx -> CowFs.streams tx CowFs.rootId) |> good what).Length

// ============================================================================
// Tests
// ============================================================================

run "private roots and cold reopen" (fun () ->
    let disk = blank ()
    let roots, close = mount "fresh" disk true
    equal "root paths" rootNames (roots |> Array.map (fun (_, path) -> text path))
    for volume, _ in roots do
        equal "one volume" true (obj.ReferenceEquals (volume, fst roots.[0]))
    let clients = Array.init 4 (grant "fresh" roots)
    for i in 0 .. 3 do save "same name" clients.[i] "same.txt" (pattern i 3000)
    for i in 0 .. 3 do
        save "own name" clients.[i] (sprintf "only%d" i) (pattern (20 + i) 10)
        for j in 0 .. 3 do
            if j <> i then expectAbsent "private" clients.[j] (sprintf "only%d" i)
    for i in 0 .. 3 do
        expectFile "own data" clients.[i] "same.txt" (pattern i 3000)
        // Neither a sibling nor the root above can be named.
        for path in [ "..\\W\\same.txt"; "..\\D\\same.txt"; ".."; "\\..\\W" ] do
            if (tryOpen clients.[i] path 1u).Status = 0u then failwithf "root %d opened %s" i path
        for name in rootNames do expectAbsent "a root" clients.[i] name
    // A handle means nothing to the client of another root.
    let handle = (tryOpen clients.[0] "same.txt" 1u |> succeed "foreign handle").Handle
    refusedWith "foreign handle" invalidHandle (readHandle clients.[1] handle 10)
    let related : NtFileService.Request = { openRequest "" 1u with Related = handle }
    if (NtFileService.dispatch clients.[1] related).Status = 0u then failwith "a foreign handle served as an anchor"
    for client in clients do NtFileService.revoke client
    close ()

    let next = restart disk
    let roots, close = mount "reopen" next false
    equal "reopening writes nothing" 0 next.Writes
    let clients = Array.init 4 (grant "reopen" roots)
    for i in 0 .. 3 do
        expectFile "reopened" clients.[i] "same.txt" (pattern i 3000)
        expectFile "reopened own" clients.[i] (sprintf "only%d" i) (pattern (20 + i) 10)
    for client in clients do NtFileService.revoke client
    close ()
    let cow = openCow "host tool" (restart next)
    expectLayout "host tool" cow)

run "migration with colliding names" (fun () ->
    let disk, old = oldDisk ()
    let roots, close = mount "migrate" disk false
    let w = grant "migrate" roots 0
    expectFile "through W" w "P" (pattern 2 700)
    expectFile "through a link" w "W\\inner" (pattern 2 700)
    let d = grant "migrate" roots 1
    expectAbsent "D is new" d "d"
    NtFileService.revoke w
    NtFileService.revoke d
    close ()
    let cow = openCow "migrated" (restart disk)
    expectMigrated "migrated" cow old
    CowFs.close cow
    // The second mount finds the marker.
    let again = restart disk
    let _, close = mount "again" again false
    close ()
    equal "migrates once" 0 again.Writes
    expectMigrated "still migrated" (openCow "again" (restart again)) old)

run "empty and nearly new volumes" (fun () ->
    // As left by a crash between formatting and the layout.
    let disk = blank ()
    CowFs.format disk.Device |> scoped "format" |> CowFs.close
    let _, close = mount "no layout yet" disk false
    close ()
    expectLayout "no layout yet" (openCow "no layout yet" (restart disk))
    // Without the marker, a perfect set of names is still the contents of W.
    let disk = blank ()
    let cow = CowFs.format disk.Device |> scoped "format"
    for name in rootNames do create "lookalike" cow CowFs.rootId name true |> ignore
    CowFs.close cow
    let _, close = mount "lookalike" disk false
    close ()
    let cow = openCow "lookalike" (restart disk)
    expectLayout "lookalike" cow
    equal "lookalike contents" (Array.sort rootNames) (names "lookalike" cow (find "lookalike" cow [ "W" ]).Id))

run "migration is atomic" (fun () ->
    let source, old = oldDisk ()
    let mutable fuel = 0
    let mutable finished = false
    let mutable untouched = 0
    while not finished do
        let disk = restart source
        disk.Fuel <- fuel
        match NtFileVolume.mountProfile disk.Device false now with
        | Some (_, close) ->
            close ()
            finished <- true
        | None -> ()
        let next = restart disk
        let cow = openCow "after a failure" next
        if Option.isNone (getMeta "after a failure" cow CowFs.rootId layoutTag) then
            untouched <- untouched + 1
            expectOld "untouched" cow [] old
        else expectMigrated "completed" cow old
        CowFs.close cow
        // Whatever happened, the next launch succeeds.
        let _, close = mount "retry" next false
        close ()
        expectMigrated "retried" (openCow "retried" (restart next)) old
        fuel <- fuel + 1
        if fuel > 5000 then failwith "migration never finished"
    if untouched < 3 then failwithf "only %d failures came before the commit" untouched)

run "fail closed" (fun () ->
    refuseMount "blank media" (blank ()) false
    let garbage = Disk(Map.ofList [ 0L, pattern 1 blockBytes ], diskBlocks, true)
    refuseMount "garbage" garbage false
    refuseMount "garbage as fresh" garbage true

    let disk = blank ()
    let _, close = mount "base" disk true
    close ()
    refuseMount "formatted as fresh" (restart disk) true
    refuseMount "read-only media" (Disk(disk.Image, diskBlocks, false)) false
    let dead = restart disk
    dead.Live <- false
    refuseMount "revoked media" dead false

    let damaged what (damage: CowFs.Volume -> unit) =
        let copy = restart disk
        let cow = openCow what copy
        damage cow
        CowFs.close cow
        refuseMount what (restart copy) false
    let marker value cow = setMeta "marker" cow CowFs.rootId layoutTag (Some value)
    damaged "empty marker" (marker [||])
    damaged "short marker" (marker (Array.sub layoutMark 0 7))
    damaged "long marker" (marker (Array.append layoutMark [| 0uy |]))
    damaged "later version" (marker (Array.append (ascii "NTROOTS") [| 2uy |]))
    for name in rootNames do
        damaged (name + " missing") (fun cow -> unlink "damage" cow CowFs.rootId name)
        damaged (name + " is a file") (fun cow ->
            unlink "damage" cow CowFs.rootId name
            create "damage" cow CowFs.rootId name false |> ignore)
    damaged "wrong spelling" (fun cow ->
        edit cow (fun tx ->
            CowFs.moveEntry tx CowFs.rootId (u16 "Hives") CowFs.rootId (u16 "HIVES") NtFileNames.fold false)
        |> good "damage")
    damaged "extra entry" (fun cow -> create "damage" cow CowFs.rootId "X" true |> ignore)
    // One file in two roots would let one client reach the data of the other.
    damaged "link between roots" (fun cow ->
        let file = create "damage" cow (find "damage" cow [ "W" ]).Id "a" false
        link "damage" cow file (find "damage" cow [ "D" ]).Id "b")
    // Two links within one root are fine.
    let copy = restart disk
    let cow = openCow "inner link" copy
    let home = (find "inner link" cow [ "P" ]).Id
    let file = create "inner link" cow home "a" false
    link "inner link" cow file home "b"
    CowFs.close cow
    let _, close = mount "inner link" (restart copy) false
    close ()

    // A stream too long to copy keeps the old volume as it was.
    let disk, _ = oldDisk ()
    let cow = openCow "long stream" disk
    let stream = (edit cow (fun tx -> CowFs.createStream tx CowFs.rootId (u16 "long") NtFileNames.fold) |> good "long").Id
    edit cow (fun tx -> CowFs.resizeStream tx stream (1L <<< 40)) |> good "long"
    CowFs.close cow
    refuseMount "long stream" (restart disk) false)

run "revocation" (fun () ->
    let disk = blank ()
    let roots, close = mount "revocation" disk true
    let gate = ref true
    let w = grantLive "revocation" roots 0 (fun () -> gate.Value)
    let d = grant "revocation" roots 1
    save "before" w "file" (pattern 1 100)
    save "before" d "file" (pattern 2 100)
    let handle = (tryOpen w "file" 1u |> succeed "before").Handle
    gate.Value <- false
    refusedWith "revoked open" dismounted (tryOpen w "file" 1u)
    gate.Value <- true
    refusedWith "revocation is final" dismounted (readHandle w handle 10)
    expectFile "the other root lives" d "file" (pattern 2 100)
    // A new grant of the same root is a new client.
    let again = grant "again" roots 0
    refusedWith "old handle" invalidHandle (readHandle again handle 10)
    expectFile "again" again "file" (pattern 1 100)
    disk.Live <- false
    refusedWith "media revoked, W" dismounted (tryOpen again "file" 1u)
    refusedWith "media revoked, D" dismounted (tryOpen d "file" 1u)
    disk.Live <- true
    close ()
    close ()
    refusedWith "closed" dismounted (tryOpen d "file" 1u))

run "reset" (fun () ->
    let first = blank ()
    let roots, close = mount "first" first true
    let client = grant "first" roots 0
    save "first" client "secret" (pattern 1 100)
    NtFileService.revoke client
    close ()
    // The provider replaces the media; only then may the caller say fresh again.
    refuseMount "reset without new media" (restart first) true
    let second = blank ()
    let roots, close = mount "second" second true
    for i in 0 .. 3 do
        let client = grant "second" roots i
        expectAbsent "after a reset" client "secret"
        NtFileService.revoke client
    close ()
    let roots, close = mount "first again" (restart first) false
    let client = grant "first again" roots 0
    expectFile "the old media is independent" client "secret" (pattern 1 100)
    close ())

run "snapshots and branches" (fun () ->
    let disk, old = oldDisk ()
    let cow = openCow "branches" disk
    let before = CowFs.snapshot cow (ascii "before") |> scoped "before"
    mountView "primary" cow |> ignore
    expectMigrated "primary" cow old

    // A snapshot of the old layout cannot be migrated, but a branch of it can.
    equal "old snapshot" true (Option.isNone (NtFileVolume.mountRoots before now))
    expectOld "old snapshot" before [] old
    let branch = CowFs.clone before (ascii "branch") |> scoped "branch"
    let branchRoots = mountView "branch" branch
    expectMigrated "branch" branch old
    expectOld "old snapshot, after its branch" before [] old

    // The same view can be mounted again once its clients are gone.
    let primary = mountView "primary" cow
    let w = grant "primary" primary 0
    let b = grant "branch" branchRoots 0
    save "primary" w "new" (pattern 5 100)
    expectAbsent "the branch" b "new"
    save "branch" b "new" (pattern 6 100)
    expectFile "primary keeps its own" w "new" (pattern 5 100)

    // A snapshot of the new layout can be read, and never written.
    let after = CowFs.snapshot cow (ascii "after") |> scoped "after"
    let s = grant "snapshot" (mountView "snapshot" after) 0
    save "primary" w "new" (pattern 7 100)
    expectFile "the snapshot" s "new" (pattern 5 100)
    if (tryOpen s "more" 3u).Status < 0xC0000000u then failwith "a snapshot accepted a new file"
    expectAbsent "the snapshot" s "more"

    let copy = CowFs.clone after (ascii "copy") |> scoped "copy"
    let c = grant "copy" (mountView "copy" copy) 0
    save "copy" c "more" (pattern 8 100)
    expectAbsent "the primary" w "more"
    CowFs.dropRoot cow (ascii "copy") |> scoped "drop"
    refusedWith "dropped branch" dismounted (tryOpen c "more" 1u)
    expectFile "the primary lives" w "new" (pattern 7 100)
    CowFs.close cow

    let cow = openCow "cold branches" (restart disk)
    let branch = CowFs.openRoot cow (ascii "branch") |> scoped "cold branch"
    expectFile "cold branch" (grant "cold" (mountView "cold" branch) 0) "new" (pattern 6 100)
    CowFs.close cow)

// ---- Names stored by path ----

/// A volume of version 1, which format no longer writes. Entries are parent, name, id,
/// and the data of a file or None for a directory; ids start at 2, without gaps.
let versionOne (entries: (int64 * string * int64 * byte[] option) list) : Disk =
    let must (result: Result<'a, BlockTree.ErrorCode>) : 'a =
        match result with
        | Ok value -> value
        | Error e -> failwithf "version 1: %A" e
    let big (n: int64) : byte[] =
        let bytes = Array.zeroCreate<byte> 8
        BinaryPrimitives.WriteInt64BigEndian (Span<byte> (bytes, 0, 8), n)
        bytes
    let disk = blank ()
    let tx = BlockTree.format disk.Device |> must |> BlockTree.beginWrite |> must
    let next = 2L + int64 entries.Length
    BlockTree.put tx [| 0uy |] (Array.concat [ ascii "CowFs"; [| 0uy; 0uy; 1uy |]; big next ]) |> must
    for parent, name, id, data in entries do
        let kind, length = match data with None -> 1uy, 0L | Some bytes -> 0uy, int64 bytes.Length
        BlockTree.put tx (Array.concat [ [| 1uy |]; big parent; ascii name ]) (Array.concat [ [| kind |]; big id; big length ]) |> must
        match data with
        | Some bytes -> BlockTree.put tx (Array.concat [ [| 2uy |]; big id; big 0L ]) bytes |> must
        | None -> ()
    BlockTree.commit tx |> must
    disk

let mkdir what volume path = CowFs.mkdir volume path |> scoped (what + ", mkdir")
let writePath what volume path data = CowFs.writeFile volume path data |> scoped (what + ", writeFile")
let readPath what volume path = CowFs.readFile volume path |> scoped (what + ", readFile")

run "names stored by path" (fun () ->
    let byPath () =
        let disk = blank ()
        let cow = CowFs.format disk.Device |> scoped "by path"
        mkdir "by path" cow [| "docs" |]
        mkdir "by path" cow [| "docs"; "Deep" |]
        mkdir "by path" cow [| "w" |]
        writePath "by path" cow [| "docs"; "Deep"; "readme.txt" |] (pattern 1 900)
        writePath "by path" cow [| "docs"; "UPPER" |] (pattern 2 90)
        // Two spare names of the migration, one of them only once it is folded.
        writePath "by path" cow [| "$aaaaaaaa" |] (pattern 3 30)
        writePath "by path" cow [| "$BAAAAAAA" |] (pattern 4 40)
        CowFs.close cow
        disk
    let old () =
        versionOne [ 1L, "docs", 2L, None
                     2L, "Deep", 3L, None
                     1L, "w", 4L, None
                     3L, "readme.txt", 5L, Some (pattern 1 900)
                     2L, "UPPER", 6L, Some (pattern 2 90)
                     1L, "$aaaaaaaa", 7L, Some (pattern 3 30)
                     1L, "$BAAAAAAA", 8L, Some (pattern 4 40) ]
    for what, make in [ "version 2", byPath; "version 1", old ] do
        let disk : Disk = make ()
        let roots, close = mount what disk false
        let client = grant what roots 0
        for path in [ "docs\\Deep\\readme.txt"; "DOCS\\DEEP\\README.TXT"; "Docs\\deep\\ReadMe.txt" ] do
            expectFile (what + ", " + path) client path (pattern 1 900)
        expectFile what client "docs\\upper" (pattern 2 90)
        expectFile what client "$AAAAAAAA" (pattern 3 30)
        expectFile what client "$baaaaaaa" (pattern 4 40)
        NtFileService.revoke client
        close ()
        let next = restart disk
        let _, close = mount (what + ", again") next false
        close ()
        equal (what + ", migrates once") 0 next.Writes
        let cow = openCow what (restart next)
        expectLayout what cow
        // find also checks every spelling.
        let home = find what cow [ "W" ]
        equal (what + ", root names") (Array.sort [| "docs"; "w"; "$aaaaaaaa"; "$BAAAAAAA" |]) (names what cow home.Id)
        equal (what + ", inner names") (Array.sort [| "Deep"; "UPPER" |]) (names what cow (find what cow [ "W"; "docs" ]).Id)
        equal (what + ", file size") 900L (find what cow [ "W"; "docs"; "Deep"; "readme.txt" ]).Length
        CowFs.close cow)

run "names which collide without case" (fun () ->
    let check what (disk: Disk) (files: (string[] * byte[]) list) =
        refuseMount what disk false
        refuseMount (what + ", cold") (restart disk) false
        let cow = openCow what (restart disk)
        for path, data in files do sameBytes (what + ", kept") data (readPath what cow path)
        equal (what + ", no marker") None (getMeta what cow CowFs.rootId layoutTag)
        CowFs.close cow
    for folder in [ [||]; [| "docs" |] ] do
        for first, second in [ "foo", "FOO"; "foo", "Foo" ] do
            let what = sprintf "%d deep, %s and %s" folder.Length first second
            let files = [ Array.append folder [| first |], pattern 1 50; Array.append folder [| second |], pattern 2 60 ]
            let disk = blank ()
            let cow = CowFs.format disk.Device |> scoped what
            if folder.Length > 0 then mkdir what cow folder
            for path, data in files do writePath what cow path data
            CowFs.close cow
            check what disk files
    check "version 1"
        (versionOne [ 1L, "docs", 2L, None; 2L, "foo", 3L, Some (pattern 1 50); 2L, "FOO", 4L, Some (pattern 2 60) ])
        [ [| "docs"; "foo" |], pattern 1 50; [| "docs"; "FOO" |], pattern 2 60 ])

// ---- The applications of a machine ----
//
// The view here is the primary root. NtBranches uses a named one, as does the last test.

let alpha = "nt.alpha"
let beta = "nt.beta"
let retry = 0xC000022Du

let prepare what view app = equal (what + ", prepare " + app) true (NtFileVolume.prepareRoot view app)

let serveView what (view: CowFs.Volume) : NtFileService.Volume =
    match NtFileService.mount view now with
    | Ok volume -> volume
    | Error status -> failwithf "%s: mount failed with %08X" what status

let appRoots what volume app : Roots =
    match NtFileVolume.machineRoots volume app with
    | Some roots -> roots
    | None -> failwithf "%s: machineRoots returned None for %s" what app

/// Two applications, their private disks and an asset, all in one shared root.
let machineDisk () : Disk =
    let disk = blank ()
    let cow = CowFs.format disk.Device |> scoped "machine"
    writePath "machine" cow [| "GAME.PAK" |] (pattern 30 5000)
    for app in [ alpha; beta ] do
        writePath "machine" cow [| "disk-" + app |] (pattern app.Length 512)
        prepare "machine" cow app
    CowFs.close cow
    disk

let machineNames = Array.sort [| "Apps"; "GAME.PAK"; "disk-" + alpha; "disk-" + beta |]

run "applications of a machine" (fun () ->
    let disk = machineDisk ()
    let check what cow =
        equal (what + ", root") machineNames (names what cow CowFs.rootId)
        equal (what + ", applications") [| alpha; beta |] (names what cow (find what cow [ "Apps" ]).Id)
        for app in [ alpha; beta ] do
            equal (what + ", folders") (Array.sort rootNames) (names what cow (find what cow [ "Apps"; app ]).Id)
            sameBytes (what + ", disk") (pattern app.Length 512) (readPath what cow [| "disk-" + app |])
        sameBytes (what + ", asset") (pattern 30 5000) (readPath what cow [| "GAME.PAK" |])
    let cow = openCow "machine" disk
    check "machine" cow
    let before = disk.Writes
    for app in [ alpha; beta ] do prepare "again" cow app
    let volume = serveView "machine" cow
    let roots = [| appRoots "machine" volume alpha; appRoots "machine" volume beta |]
    equal "preparing twice writes nothing" before disk.Writes
    for root in roots do
        equal "four roots" 4 root.Length
        for shared, _ in root do equal "one shared volume" true (obj.ReferenceEquals (shared, volume))

    let clients = roots |> Array.map (fun root -> Array.init 4 (grant "machine" root))
    for a in 0 .. 1 do
        for i in 0 .. 3 do
            save "same name" clients.[a].[i] "same.txt" (pattern (10 * a + i) 3000)
            save "own name" clients.[a].[i] (sprintf "only%d%d" a i) (pattern (40 + 10 * a + i) 10)
    for a in 0 .. 1 do
        for i in 0 .. 3 do
            let client = clients.[a].[i]
            expectFile "own data" client "same.txt" (pattern (10 * a + i) 3000)
            for b in 0 .. 1 do
                for j in 0 .. 3 do
                    if (a, i) <> (b, j) then expectAbsent "private" client (sprintf "only%d%d" b j)
            for name in [ "Apps"; alpha; beta; "GAME.PAK"; "disk-" + alpha; "disk-" + beta ] do
                expectAbsent "of the machine" client name
            for path in [ ".."; "..\\..\\" + beta + "\\W\\same.txt"; "..\\..\\..\\disk-" + alpha
                          "\\..\\D"; "\\Apps\\" + alpha + "\\W\\same.txt" ] do
                if (tryOpen client path 1u).Status = 0u then failwithf "application %d, root %d opened %s" a i path
    let handle = (tryOpen clients.[0].[0] "same.txt" 1u |> succeed "foreign handle").Handle
    refusedWith "handle of another application" invalidHandle (readHandle clients.[1].[0] handle 10)

    // One application ends. The volume stays mounted for the other, and for the next.
    for client in clients.[0] do NtFileService.revoke client
    refusedWith "ended application" dismounted (tryOpen clients.[0].[0] "same.txt" 1u)
    expectFile "the other goes on" clients.[1].[0] "same.txt" (pattern 10 3000)
    let again = grant "again" (appRoots "again" volume alpha) 0
    expectFile "the same application again" again "same.txt" (pattern 0 3000)

    // Another one can join a machine in use.
    prepare "joining" cow "nt.gamma"
    let gamma = grant "joining" (appRoots "joining" volume "nt.gamma") 0
    expectAbsent "joining" gamma "same.txt"
    CowFs.close cow

    let next = restart disk
    let cow = openCow "cold" next
    for app in [ alpha; beta; "nt.gamma" ] do prepare "cold" cow app
    let volume = serveView "cold" cow
    let roots = [| appRoots "cold" volume alpha; appRoots "cold" volume beta |]
    equal "a cold start writes nothing" 0 next.Writes
    for a in 0 .. 1 do
        for i in 0 .. 3 do
            let client = grant "cold" roots.[a] i
            expectFile "cold" client "same.txt" (pattern (10 * a + i) 3000)
            NtFileService.revoke client
    CowFs.close cow)

run "calls to a shared volume are serialized" (fun () ->
    let cow = openCow "serialized" (machineDisk ())
    let volume = serveView "serialized" cow
    let other = grant "serialized" (appRoots "serialized" volume beta) 0
    save "serialized" other "file" (pattern 1 100)
    // A liveness check runs inside a call. One made from there must not enter the volume.
    let armed = ref false
    let seen = ref 0u
    let live () =
        if armed.Value then
            armed.Value <- false
            seen.Value <- (tryOpen other "file" 1u).Status
        true
    let client = grantLive "serialized" (appRoots "serialized" volume alpha) 0 live
    armed.Value <- true
    save "outer call" client "mine" (pattern 2 100)
    equal "inner call" retry seen.Value
    expectFile "afterwards" other "file" (pattern 1 100)
    expectFile "outer data" client "mine" (pattern 2 100))

run "application ids" (fun () ->
    let long = String('A', 128)
    // Each has a folder of its own, even for a client which ignores case.
    let folders =
        [ "nt.alpha", "nt.alpha"
          "nt.Alpha", "nt.alpha~80"
          "NT.ALPHA", "nt.alpha~BF"
          "a:b", "a+b"
          "a.b", "a.b"
          "a-b", "a-b"
          "a_b", "a_b"
          "A:b", "a+b~1"
          "0", "0"
          long, String('a', 128) + "~" + String('F', 32) ]
    let disk = blank ()
    let cow = CowFs.format disk.Device |> scoped "ids"
    for app, _ in folders do prepare "ids" cow app
    equal "folder names" (folders |> List.map snd |> Array.ofList |> Array.sort) (names "ids" cow (find "ids" cow [ "Apps" ]).Id)
    let folded = folders |> List.map (fun (_, folder) -> text (NtFileNames.fold (u16 folder))) |> List.distinct
    equal "distinct without case" folders.Length folded.Length
    let volume = serveView "ids" cow
    let clients = folders |> List.map (fun (app, _) -> app, grant "ids" (appRoots "ids" volume app) 0)
    for app, client in clients do save app client "id" (u16 app)
    for app, client in clients do expectFile app client "id" (u16 app)

    let writes = disk.Writes
    for app in [ null; ""; "."; ".."; "a..b"; "a."; "a:"; "-a"; ":a"; "a b"; "a/b"; "a\\b"; "a+b"; "a~1"; "../a"
                 "a\000"; "\u00E9"; "a\u0141"; String('a', 129) ] do
        equal (sprintf "prepare %A" app) false (NtFileVolume.prepareRoot cow app)
        equal (sprintf "roots of %A" app) true (Option.isNone (NtFileVolume.machineRoots volume app))
    equal "a bad id writes nothing" writes disk.Writes)

run "a damaged machine is refused" (fun () ->
    let disk = machineDisk ()
    /// spared: whether the damage leaves the other application alone.
    let damaged what (spared: bool) (damage: CowFs.Volume -> unit) =
        let copy = restart disk
        let cow = openCow what copy
        damage cow
        CowFs.close cow
        let next = restart copy
        let cow = openCow what next
        equal (what + ", refused") false (NtFileVolume.prepareRoot cow alpha)
        equal (what + ", other application") spared (NtFileVolume.prepareRoot cow beta)
        equal (what + ", writes") 0 next.Writes
        CowFs.close cow
    let appId cow = (find "damage" cow [ "Apps"; alpha ]).Id
    let respell cow (parent: int64) (name: string) (other: string) =
        edit cow (fun tx -> CowFs.moveEntry tx parent (u16 name) parent (u16 other) NtFileNames.fold false) |> good "damage"
    for name in rootNames do
        damaged (name + " missing") true (fun cow -> unlink "damage" cow (appId cow) name)
        damaged (name + " is a file") true (fun cow ->
            unlink "damage" cow (appId cow) name
            create "damage" cow (appId cow) name false |> ignore)
    damaged "extra entry" true (fun cow -> create "damage" cow (appId cow) "X" true |> ignore)
    damaged "folder misspelled" true (fun cow -> respell cow (appId cow) "Hives" "HIVES")
    damaged "application misspelled" true (fun cow ->
        respell cow (find "damage" cow [ "Apps" ]).Id alpha "NT.Alpha")
    damaged "no application marker" true (fun cow -> setMeta "damage" cow (appId cow) layoutTag None)
    damaged "later application marker" true (fun cow ->
        setMeta "damage" cow (appId cow) layoutTag (Some (Array.append (ascii "NTROOTS") [| 2uy |])))
    damaged "no machine marker" false (fun cow -> setMeta "damage" cow CowFs.rootId layoutTag None)
    damaged "marker of a profile" false (fun cow -> setMeta "damage" cow CowFs.rootId layoutTag (Some layoutMark))
    damaged "Apps missing" false (fun cow -> respell cow CowFs.rootId "Apps" "Lost")
    damaged "Apps misspelled" false (fun cow -> respell cow CowFs.rootId "Apps" "APPS")
    // Paths do not fold, so they can add a second Apps.
    damaged "Apps twice" false (fun cow -> mkdir "damage" cow [| "apps" |])

    // Binding creates nothing: an application must have been prepared.
    let copy = restart disk
    let cow = openCow "unprepared" copy
    let volume = serveView "unprepared" cow
    equal "unprepared" true (Option.isNone (NtFileVolume.machineRoots volume "nt.gamma"))
    unlink "unprepared" cow (appId cow) "P"
    equal "incomplete" true (Option.isNone (NtFileVolume.machineRoots volume alpha))
    appRoots "sibling" volume beta |> ignore
    // One file in two applications would let one reach the data of the other.
    let file = create "unprepared" cow (find "unprepared" cow [ "Apps"; beta; "W" ]).Id "a" false
    prepare "unprepared" cow "nt.gamma"
    link "unprepared" cow file (find "unprepared" cow [ "Apps"; "nt.gamma"; "W" ]).Id "b"
    for app in [ beta; "nt.gamma" ] do
        equal (app + ", linked") true (Option.isNone (NtFileVolume.machineRoots volume app))
    CowFs.close cow

    // An Apps from before the layout belongs to somebody else.
    let cow = CowFs.format (blank ()).Device |> scoped "foreign"
    create "foreign" cow CowFs.rootId "Apps" true |> ignore
    equal "foreign Apps" false (NtFileVolume.prepareRoot cow alpha))

run "neither layout becomes the other" (fun () ->
    let machine = machineDisk ()
    refuseMount "machine as a profile" (restart machine) false
    let next = restart machine
    let cow = openCow "machine as a profile" next
    equal "machine as roots" true (Option.isNone (NtFileVolume.mountRoots cow now))
    equal "machine is untouched" machineNames (names "machine" cow CowFs.rootId)
    equal "machine writes" 0 next.Writes

    let disk = blank ()
    let _, close = mount "profile" disk true
    close ()
    let next = restart disk
    let cow = openCow "profile" next
    equal "profile as a machine" false (NtFileVolume.prepareRoot cow alpha)
    expectLayout "profile is untouched" cow
    equal "profile writes" 0 next.Writes)

run "preparing is atomic" (fun () ->
    let source = blank ()
    let cow = CowFs.format source.Device |> scoped "atomic"
    writePath "atomic" cow [| "disk-" + alpha |] (pattern 1 512)
    CowFs.close cow
    let mutable fuel = 0
    let mutable finished = false
    let mutable untouched = 0
    while not finished do
        let disk = restart source
        let cow = openCow "atomic" disk
        disk.Fuel <- fuel
        finished <- NtFileVolume.prepareRoot cow alpha
        let next = restart disk
        let cow = openCow "after a failure" next
        if (names "after a failure" cow CowFs.rootId).Length = 1 then
            untouched <- untouched + 1
            equal "no marker" None (getMeta "after a failure" cow CowFs.rootId layoutTag)
        prepare "retry" cow alpha
        equal "retried" (Array.sort rootNames) (names "retry" cow (find "retry" cow [ "Apps"; alpha ]).Id)
        sameBytes "retried disk" (pattern 1 512) (readPath "retry" cow [| "disk-" + alpha |])
        fuel <- fuel + 1
        if fuel > 5000 then failwith "preparing never finished"
    if untouched < 1 then failwith "no failure came before the commit")

run "revoked machines and their branches" (fun () ->
    let disk = blank ()
    let cow = CowFs.format disk.Device |> scoped "machines"
    let first = CowFs.createRoot cow (ascii "first") |> scoped "first"
    for app in [ alpha; beta ] do prepare "first" first app
    let volume = serveView "first" first
    let gate = ref true
    let a = grantLive "first" (appRoots "first" volume alpha) 0 (fun () -> gate.Value)
    let b = grant "first" (appRoots "first" volume beta) 0
    save "first" a "file" (pattern 1 100)
    save "first" b "file" (pattern 2 100)
    gate.Value <- false
    refusedWith "revoked application" dismounted (tryOpen a "file" 1u)
    gate.Value <- true
    refusedWith "revocation is final" dismounted (tryOpen a "file" 1u)
    expectFile "its neighbour" b "file" (pattern 2 100)

    // A snapshot has what was prepared, and cannot get more.
    let saved = CowFs.snapshot first (ascii "saved") |> scoped "saved"
    prepare "snapshot" saved alpha
    equal "new application in a snapshot" false (NtFileVolume.prepareRoot saved "nt.gamma")
    let copy = CowFs.clone saved (ascii "copy") |> scoped "copy"
    prepare "copy" copy "nt.gamma"
    let copied = serveView "copy" copy
    let c = grant "copy" (appRoots "copy" copied alpha) 0
    expectFile "copy starts equal" c "file" (pattern 1 100)
    save "copy" c "file" (pattern 3 100)
    save "first" b "file" (pattern 4 100)
    let again = grant "first" (appRoots "first" volume alpha) 0
    expectFile "first keeps its own" again "file" (pattern 1 100)
    expectFile "copy keeps its own" (grant "copy" (appRoots "copy" copied beta) 0) "file" (pattern 2 100)
    equal "first has no third application" true (Option.isNone (NtFileVolume.machineRoots volume "nt.gamma"))

    CowFs.dropRoot cow (ascii "copy") |> scoped "drop"
    refusedWith "dropped machine" dismounted (tryOpen c "file" 1u)
    equal "prepare in a dropped machine" false (NtFileVolume.prepareRoot copy alpha)
    equal "roots of a dropped machine" true (Option.isNone (NtFileVolume.machineRoots copied alpha))
    expectFile "first lives" again "file" (pattern 1 100)
    disk.Live <- false
    refusedWith "media revoked" dismounted (tryOpen again "file" 1u)
    equal "prepare on revoked media" false (NtFileVolume.prepareRoot first alpha)

    let cow = openCow "cold machines" (restart disk)
    let first = CowFs.openRoot cow (ascii "first") |> scoped "cold first"
    prepare "cold first" first beta
    expectFile "cold first" (grant "cold" (appRoots "cold" (serveView "cold" first) beta) 0) "file" (pattern 4 100)
    equal "the primary root is empty" [||] (names "cold machines" cow CowFs.rootId))

// ---- The tail of a desktop disk ----

let sectorBytes = 512
let legacySectors = 33793L
let tailBlocks = 4096L
let desktopSectors = legacySectors + tailBlocks * 8L + 1L

let trailer (legacy: uint64) (blocks: uint64) : byte[] =
    let sector = Array.zeroCreate<byte> sectorBytes
    Array.blit (ascii "RBTNTFS1") 0 sector 0 8
    BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (sector, 8, 8), legacy)
    BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (sector, 16, 8), blocks)
    sector

run "trailer" (fun () ->
    let desktop = trailer 33793UL 4096UL
    equal "desktop" (Some (33793L, 4096L)) (NtFileVolume.tailLayout desktopSectors desktop)
    let gameLegacy = 33793L + 262144L + 1000L
    let gameSectors = gameLegacy + 49152L * 8L + 1L
    equal "game" (Some (gameLegacy, 49152L)) (NtFileVolume.tailLayout gameSectors (trailer (uint64 gameLegacy) 49152UL))
    let refuse what sectors (sector: byte[]) = equal what None (NtFileVolume.tailLayout sectors sector)
    for sectors in [ desktopSectors - 1L; desktopSectors + 1L; desktopSectors + 8L; 1L; 0L; -1L; Int64.MaxValue ] do
        refuse (sprintf "%d sectors" sectors) sectors desktop
    for i in 0 .. sectorBytes - 1 do
        let bad = Array.copy desktop
        bad.[i] <- bad.[i] ^^^ 0x80uy
        refuse (sprintf "byte %d" i) desktopSectors bad
    refuse "short" desktopSectors (Array.sub desktop 0 511)
    refuse "long" desktopSectors (Array.append desktop [| 0uy |])
    // Consistent, but neither of the known shapes.
    refuse "other legacy size" (desktopSectors + 1L) (trailer 33794UL 4096UL)
    refuse "other block count" (desktopSectors + 8L) (trailer 33793UL 4097UL)
    refuse "game without its profile" (33793L + 49152L * 8L + 1L) (trailer 33793UL 49152UL)
    refuse "negative legacy" desktopSectors (trailer UInt64.MaxValue 4096UL)
    refuse "negative blocks" desktopSectors (trailer 33793UL UInt64.MaxValue))

/// A disk of sectors in one array, which records every transfer.
type Sectors(data: byte[]) =
    member val Loads = ResizeArray<int64 * int> ()
    member val Stores = ResizeArray<int64 * int> ()
    member val Syncs = 0 with get, set
    member val Failing = false with get, set
    member _.Data = data
    member s.Disk : NtFileVolume.SectorDisk =
        { Sectors = int64 (data.Length / sectorBytes)
          Load = fun sector target ->
              s.Loads.Add (sector, target.Length)
              if not s.Failing then Array.blit data (int sector * sectorBytes) target 0 target.Length
              not s.Failing
          Store = fun sector source ->
              s.Stores.Add (sector, source.Length)
              if not s.Failing then Array.blit source 0 data (int sector * sectorBytes) source.Length
              not s.Failing
          Sync = fun () ->
              s.Syncs <- s.Syncs + 1
              not s.Failing }

/// Nonzero legacy sectors, a formatted volume and the trailer.
let desktopDisk () : byte[] =
    let volume = Disk(Map.empty, tailBlocks, true)
    CowFs.format volume.Device |> scoped "tail format" |> CowFs.close
    let data = Array.zeroCreate<byte> (int desktopSectors * sectorBytes)
    Array.fill data 0 (int legacySectors * sectorBytes) 0xA5uy
    for KeyValue (index, block) in volume.Image do
        Array.blit block 0 data (int (legacySectors + index * 8L) * sectorBytes) blockBytes
    Array.blit (trailer (uint64 legacySectors) (uint64 tailBlocks)) 0 data (data.Length - sectorBytes) sectorBytes
    data

run "desktop disk" (fun () ->
    let disk = Sectors(desktopDisk ())
    let mountTail what (sectors: Sectors) =
        match NtFileVolume.mountTail sectors.Disk now with
        | Some mounted -> mounted
        | None -> failwithf "%s: mountTail returned None" what
    let roots, legacy, close = mountTail "desktop" disk
    equal "legacy sectors" legacySectors legacy
    let client = grant "desktop" roots 0
    save "desktop" client "file" (pattern 1 50000)
    NtFileService.revoke client
    close ()

    equal "first transfer" (desktopSectors - 1L, sectorBytes) disk.Loads.[0]
    let inTail (sector: int64, length: int) =
        length = blockBytes && sector >= legacySectors && (sector - legacySectors) % 8L = 0L &&
        sector + 8L <= desktopSectors - 1L
    equal "whole blocks are read" true (disk.Loads |> Seq.skip 1 |> Seq.forall inTail)
    equal "whole blocks are written" true (disk.Stores.Count > 0 && Seq.forall inTail disk.Stores)
    equal "flushed" true (disk.Syncs > 0)
    let legacyBytes = int legacySectors * sectorBytes
    equal "legacy sectors are untouched" true (Array.forall ((=) 0xA5uy) (Array.sub disk.Data 0 legacyBytes))
    sameBytes "trailer is untouched" (trailer 33793UL 4096UL) (Array.sub disk.Data (disk.Data.Length - sectorBytes) sectorBytes)

    // Nothing reaches the disk after the close.
    let transfers = disk.Loads.Count + disk.Stores.Count + disk.Syncs
    refusedWith "after close" dismounted (tryOpen client "file" 1u)
    let volume, path = roots.[0]
    equal "no grant after close" true
        (match NtFileService.grant volume 7UL 999UL (fun () -> true) path allRights with Ok _ -> false | Error _ -> true)
    equal "no transfers after close" transfers (disk.Loads.Count + disk.Stores.Count + disk.Syncs)

    let again = Sectors(Array.copy disk.Data)
    let roots, _, close = mountTail "cold desktop" again
    equal "cold mount writes nothing" 0 again.Stores.Count
    let client = grant "cold desktop" roots 0
    expectFile "cold desktop" client "file" (pattern 1 50000)
    NtFileService.revoke client
    close ()

    let refuse what (sectors: Sectors) =
        equal what true (Option.isNone (NtFileVolume.mountTail sectors.Disk now))
        equal (what + ", stores") 0 sectors.Stores.Count
    let failing = Sectors(Array.copy disk.Data)
    failing.Failing <- true
    refuse "unreadable" failing
    refuse "no sectors" (Sectors [||])
    // A valid trailer over a blank tail is never formatted.
    let unformatted = Array.copy disk.Data
    Array.fill unformatted legacyBytes (int tailBlocks * blockBytes) 0uy
    refuse "unformatted" (Sectors unformatted)
    let untrailed = Array.copy disk.Data
    Array.fill untrailed (untrailed.Length - sectorBytes) sectorBytes 0uy
    refuse "no trailer" (Sectors untrailed))

printfn "nt profile roots: all PASS"

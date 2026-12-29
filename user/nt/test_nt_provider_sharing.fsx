// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_provider_sharing.fsx
//
// NT share modes, byte range locks, oplocks and grant roots against scoped CowFs
// providers of the same volume: real NT requests on one side, real VfsScope calls
// on the other.
//
// Provider paths match names exactly while NT files them in upper case, so every
// name here is upper case. Provider paths also refuse any file with several links,
// whatever NT does, so each check runs when the file is down to one: otherwise a
// denial would prove nothing about sharing.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "NtFileNames.fs" "NtFileService.fs"

open System
open System.Collections.Generic
open System.Text

type Client = NtFileService.Client
type Request = NtFileService.Request
type Reply = NtFileService.Reply

let equal what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual
let ascii (s: string) = Encoding.ASCII.GetBytes s
let u16 (s: string) = Encoding.Unicode.GetBytes s
let pattern seed n = Array.init n (fun i -> byte (1 + (i * 31 + seed) % 255))
/// The expected bytes after a write in place.
let splice offset (data: byte[]) (old: byte[]) =
    let copy = Array.copy old
    Array.blit data 0 copy offset data.Length
    copy

// ---- NT constants ----

let success = 0u
let statusPending = 0x103u
let objectNameNotFound = 0xC0000034u
let sharingViolation = 0xC0000043u
let fileClosed = 0xC0000128u

let readData, writeData = 0x1u, 0x2u
let readAttributes, delete, synchronize, all = 0x80u, 0x10000u, 0x100000u, 0x001F01FFu
let shareNone, shareRead, shareWrite, shareDelete, shareAll = 0u, 1u, 2u, 4u, 7u
let openExisting, createNew = 1u, 2u
let opOpen, opQuery, opRead, opWrite, opDisposition = 1, 2, 3, 4, 8
let opRename, opLink, opCleanup, opClose, opLock = 9, 10, 12, 13, 19
let opOplock, opPoll = 22, 24
let sharedNow, exclusiveNow = 1u, 3u
let level1, level2 = 1u, 2u

// ---- Volumes ----

let page = 4096
let ramDevice () : BlockClient.Device =
    let blocks = Dictionary<int64, byte[]>()
    let capacity = 4096L
    let check index (data: byte[]) : Result<unit, BlockClient.BlockError> =
        if data.Length <> page then Error BlockClient.InvalidArg
        elif index < 0L || index >= capacity then Error BlockClient.OutOfBounds
        else Ok ()
    { Capacity = capacity
      BlockSize = page
      Writable = true
      IsLive = fun () -> true
      Read = fun index data ->
        check index data
        |> Result.map (fun () ->
            match blocks.TryGetValue index with
            | true, block -> Array.blit block 0 data 0 page
            | _ -> Array.fill data 0 page 0uy)
      Write = fun index data ->
        check index data |> Result.map (fun () -> blocks.[index] <- Array.copy data)
      Flush = fun () -> Ok () }

let mutable clock = 133000000000000000UL
let now () =
    clock <- clock + 10000UL
    clock

let scoped what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: %A" what e
let denied what (result: VfsScope.ScopeResult<'a>) : unit =
    match result with
    | VfsScope.Err VfsScope.Denied -> ()
    | other -> failwithf "%s: expected Denied, got %A" what other
let granted what (result: Result<'a, uint32>) : 'a =
    match result with
    | Ok value -> value
    | Error status -> failwithf "%s: status %08X" what status

let issue provider : VfsScope.Grant =
    VfsScope.issueRootGrant provider 23L "" VfsScope.ReadWrite Int64.MaxValue Int32.MaxValue |> scoped "issue"
let connectAt root volume holder : Client =
    NtFileService.grant volume holder 1UL (fun () -> true) (u16 root) all |> granted ("NT grant of " + root)
let connect volume holder = connectAt "\\" volume holder

/// One fresh volume with an NT client and a provider grant, all given up after.
let onVolume (body: CowFs.Volume -> NtFileService.Volume -> Client -> VfsScope.Grant -> unit) =
    let cow = CowFs.format (ramDevice ()) |> scoped "format"
    let volume = NtFileService.mount cow now |> granted "mount"
    let nt = connect volume 1UL
    let files = issue (CowFs.provider cow)
    body cow volume nt files
    VfsScope.revoke files
    NtFileService.revoke nt
    equal "nothing left open" true (NtFileService.quiescent volume)

// ---- NT requests ----

let req op : Request = NtFileService.request op
let send (client: Client) (request: Request) : Reply = NtFileService.dispatch client request
let status what expected (reply: Reply) =
    if reply.Status <> expected then failwithf "%s: expected status %08X, got %08X" what expected reply.Status
let good what (reply: Reply) : Reply =
    status what success reply
    reply

let tryOpen client path access share disposition : Reply =
    send client
        { req opOpen with
            Name = u16 path
            Access = access ||| readAttributes ||| synchronize
            Share = share
            Disposition = disposition }
let hold client path access share : uint64 =
    (tryOpen client path access share openExisting |> good ("open " + path)).Handle
let cleanup client h = send client { req opCleanup with Handle = h } |> status "cleanup" success
let close client h = send client { req opClose with Handle = h } |> status "close" success
let readAt client h key count : byte[] =
    (send client { req opRead with Handle = h; Access = key; Length = count } |> good "NT read").Data
let lock client h key options start length =
    send client { req opLock with Handle = h; Access = key; Options = options; Offset = start; Creation = length }
    |> status "lock" success

let put client path (data: byte[]) =
    let h = (tryOpen client path all shareAll createNew |> good ("create " + path)).Handle
    send client { req opWrite with Handle = h; Data = data } |> status ("fill " + path) success
    close client h
let load client path count : byte[] =
    let h = hold client path readData shareAll
    let data = readAt client h 0u count
    close client h
    data
let move op client path target replace =
    let h = hold client path all shareAll
    send client { req op with Handle = h; Name = u16 target; Flag = replace }
    |> status (path + " to " + target) success
    close client h
let link client path target = move opLink client path target false
let unlink client path =
    let h = hold client path delete shareAll
    send client { req opDisposition with Handle = h; Flag = true } |> status ("delete " + path) success
    close client h

// ---- Provider calls ----

let readRange grant offset count = VfsScope.readRange grant "FILE" offset count
let writeRange grant offset data = VfsScope.writeRange grant "FILE" offset data
let reads what expected result = equal what expected (scoped what result)
let writes what (data: byte[]) result = equal what data.Length (scoped what result)
let openLive grant path : VfsScope.OpenFile = VfsScope.openFile grant 23L path |> scoped ("live " + path)
let openDoc grant path : VfsScope.Document =
    VfsScope.openDocument grant 23L path VfsScope.ReadWrite |> scoped ("document " + path)
let stage doc data : VfsScope.Draft =
    let draft = VfsScope.beginDraft doc |> scoped "begin draft"
    VfsScope.writeDraft draft 0L data |> scoped "write draft"
    draft
let refuseDraft what draft =
    denied what (VfsScope.commitDraft draft)
    VfsScope.abortDraft draft

// ---- Share modes ----

let shareModes () =
    onVolume (fun _ _ nt files ->
        let original = pattern 1 100
        put nt "FILE" original
        let live = openLive files "FILE"

        // Open through a second link, then let another file replace that link. The
        // open stays, FILE is the only name left, and only the object connects them.
        // Such an open must share deletion, but it shares neither reads nor writes.
        link nt "FILE" "ALIAS"
        put nt "OTHER" (ascii "other")
        let held = hold nt "ALIAS" readData shareDelete
        move opRename nt "OTHER" "ALIAS" true
        equal "alias replaced" (ascii "other") (load nt "ALIAS" 5)
        status "NT sees one object" sharingViolation (tryOpen nt "FILE" readData shareAll openExisting)

        denied "earlier live file" (VfsScope.readOpenFile live 0L 100)
        denied "path read" (readRange files 0L 100)
        denied "path write" (writeRange files 0L [| 0uy |])
        denied "path replacement" (VfsScope.write files "FILE" [| 0uy |])
        equal "bytes under the alias open" original (readAt nt held 0u 100)

        // Cleanup gives up the share access, though the file object is still there.
        cleanup nt held
        status "handle remains" fileClosed (send nt { req opQuery with Handle = held })
        reads "live file after cleanup" original (VfsScope.readOpenFile live 0L 100)
        writes "write before close" (ascii "ONE") (writeRange files 0L (ascii "ONE"))
        close nt held
        let first = splice 0 (ascii "ONE") original
        equal "first write" first (load nt "FILE" 100)

        // Sharing reads lets the provider read, but not commit even an older draft.
        let doc = openDoc files "FILE"
        let draft = stage doc (ascii "TWO")
        let reader = hold nt "FILE" readData shareRead
        reads "shared path read" first (readRange files 0L 100)
        reads "shared live read" first (VfsScope.readOpenFile live 0L 100)
        denied "write against a reader" (writeRange files 0L [| 0uy |])
        refuseDraft "older draft" draft
        equal "bytes under the reader" first (readAt nt reader 0u 100)
        cleanup nt reader
        let draft = stage doc (ascii "TWO")
        VfsScope.commitDraft draft |> scoped "commit before close"
        close nt reader
        equal "committed" (splice 0 (ascii "TWO") original) (load nt "FILE" 100)

        // Nothing shared at all.
        let draft = stage doc (ascii "BAD")
        let alone = hold nt "FILE" readData shareNone
        denied "exclusive live read" (VfsScope.readOpenFile live 0L 1)
        refuseDraft "exclusive draft" draft
        equal "bytes under the exclusive open" (splice 0 (ascii "TWO") original) (readAt nt alone 0u 100)
        close nt alone

        VfsScope.closeDocument doc
        VfsScope.closeOpenFile live)

let isolation () =
    let bytes = pattern 2 50
    onVolume (fun _ _ nt files ->
        onVolume (fun _ _ otherNt otherFiles ->
            put nt "FILE" bytes
            put otherNt "FILE" bytes
            let held = hold nt "FILE" readData shareNone
            denied "same volume" (readRange files 0L 50)
            reads "other volume" bytes (readRange otherFiles 0L 50)
            writes "other volume write" (ascii "X") (writeRange otherFiles 0L (ascii "X"))
            equal "own bytes" bytes (readAt nt held 0u 50)
            equal "other bytes" (splice 0 (ascii "X") bytes) (load otherNt "FILE" 50)
            close nt held))

// ---- Range locks ----

let locks () =
    onVolume (fun _ volume nt files ->
        // Updated in place along with the file.
        let bytes = pattern 3 100
        put nt "FILE" bytes
        let live = openLive files "FILE"
        let write what offset (data: byte[]) =
            writes what data (writeRange files (int64 offset) data)
            Array.blit data 0 bytes offset data.Length

        // A shared lock on [20, 40).
        let h = hold nt "FILE" (readData ||| writeData) shareAll
        lock nt h 7u sharedNow 20UL 20UL
        reads "read under a shared lock" bytes (readRange files 0L 100)
        denied "write over the lock" (writeRange files 25L [| 0uy |])
        denied "write into its first byte" (writeRange files 19L [| 0uy; 0uy |])
        denied "write from its last byte" (writeRange files 39L [| 0uy; 0uy |])
        write "write up to the lock" 18 [| 201uy; 202uy |]
        write "write after the lock" 40 [| 203uy; 204uy |]
        equal "bytes under a shared lock" bytes (readAt nt h 7u 100)
        close nt h
        write "write after close" 25 [| 205uy |]

        // An exclusive one, ended by the death of its client.
        let doomed = connect volume 2UL
        let h = hold doomed "FILE" (readData ||| writeData) shareAll
        lock doomed h 7u exclusiveNow 20UL 20UL
        denied "read over the lock" (readRange files 0L 100)
        denied "live read of its first byte" (VfsScope.readOpenFile live 19L 2)
        denied "live read of its last byte" (VfsScope.readOpenFile live 39L 2)
        denied "write under an exclusive lock" (writeRange files 30L [| 0uy |])
        reads "read up to the lock" (Array.sub bytes 0 20) (readRange files 0L 20)
        reads "live read after the lock" (Array.sub bytes 40 60) (VfsScope.readOpenFile live 40L 60)
        write "write beside an exclusive lock" 40 [| 206uy |]
        equal "bytes under an exclusive lock" bytes (readAt doomed h 7u 100)
        NtFileService.revoke doomed
        reads "read after revoke" bytes (VfsScope.readOpenFile live 0L 100)
        write "write after revoke" 30 [| 207uy |]
        equal "final bytes" bytes (load nt "FILE" 100)
        VfsScope.closeOpenFile live)

// ---- Oplocks ----

/// The holder shares everything and locks nothing, so only its oplock can refuse
/// the provider. A refusal must not break the oplock either.
let oplocks () =
    onVolume (fun _ _ nt files ->
        let bytes = pattern 5 40
        put nt "FILE" bytes
        for level in [ level2; level1 ] do
            let what = sprintf "level %d oplock" level
            let h = hold nt "FILE" (readData ||| writeData) shareAll
            let reply = send nt { req opOplock with Handle = h; Access = level }
            status what statusPending reply
            equal (what + " has a ticket") true (reply.Id <> 0UL)
            let read = readRange files 0L 40
            if level = level2 then reads (what + " and a read") bytes read
            else denied (what + " and a read") read
            denied (what + " and a write") (writeRange files 0L [| 0uy |])
            send nt { req opPoll with Handle = h; Related = reply.Id }
            |> status (what + " is not broken") statusPending
            equal (what + " leaves the bytes") bytes (readAt nt h 0u 40)
            close nt h
            reads (what + " closed, read") bytes (readRange files 0L 40)
            bytes.[0] <- byte (210u + level)
            writes (what + " closed, write") bytes.[0..0] (writeRange files 0L bytes.[0..0])
        equal "bytes after both" bytes (load nt "FILE" 40))

// ---- Streams ----

let streams () =
    onVolume (fun cow _ nt files ->
        let main, side = ascii "main data", ascii "side data"
        put nt "FILE" main
        put nt "FILE:SIDE" side
        let sides = issue (CowFs.streamProvider cow [| "FILE" |] (u16 "SIDE") |> scoped "stream provider")
        let liveMain, liveSide = openLive files "FILE", openLive sides "stream"
        let doc = openDoc sides "stream"
        let readMain () = VfsScope.readOpenFile liveMain 0L 9
        let readSide () = VfsScope.readOpenFile liveSide 0L 9
        reads "stream at first" side (readSide ())

        // Held exclusively, the alternate stream is out of reach and the default is not.
        let draft = stage doc (ascii "BAD!")
        let held = hold nt "FILE:SIDE" readData shareNone
        denied "held alternate read" (readSide ())
        refuseDraft "held alternate commit" draft
        reads "default beside it" main (readMain ())
        writes "default write beside it" (ascii "MAIN") (writeRange files 0L (ascii "MAIN"))
        equal "alternate bytes" side (readAt nt held 0u 9)
        close nt held
        equal "default bytes" (ascii "MAIN data") (load nt "FILE" 9)

        // And the other way round.
        let held = hold nt "FILE" readData shareNone
        denied "held default read" (readMain ())
        denied "held default write" (writeRange files 0L [| 0uy |])
        reads "alternate beside it" side (readSide ())
        VfsScope.commitDraft (stage doc (ascii "SIDE")) |> scoped "alternate commit beside it"
        equal "default bytes while held" (ascii "MAIN data") (readAt nt held 0u 9)
        close nt held
        equal "alternate bytes after commit" (ascii "SIDE data") (load nt "FILE:SIDE" 9)

        // Locks on the same range of either stream.
        for path, barred, free, expected in
            [ "FILE", readMain, readSide, ascii "SIDE data"
              "FILE:SIDE", readSide, readMain, ascii "MAIN data" ] do
            let h = hold nt path readData shareAll
            lock nt h 0u exclusiveNow 0UL 4UL
            denied ("locked " + path) (barred ())
            reads ("beside locked " + path) expected (free ())
            close nt h
            barred () |> scoped ("unlocked " + path) |> ignore

        VfsScope.closeDocument doc
        VfsScope.closeOpenFile liveSide
        VfsScope.closeOpenFile liveMain
        VfsScope.revoke sides)

// ---- Deletion ----

let deletion () =
    onVolume (fun _ _ nt files ->
        let bytes = pattern 4 40
        put nt "ORIGINAL" bytes
        link nt "ORIGINAL" "FILE"
        unlink nt "ORIGINAL"
        let held = hold nt "FILE" readData (shareRead ||| shareWrite)
        denied "delete the remaining alias" (VfsScope.delete files "FILE")
        reads "other uses are shared" bytes (readRange files 0L 40)
        equal "object remains" bytes (readAt nt held 0u 40)
        equal "name remains" bytes (load nt "FILE" 40)
        cleanup nt held
        VfsScope.delete files "FILE" |> scoped "delete after cleanup"
        status "name is gone" objectNameNotFound (tryOpen nt "FILE" 0u shareAll openExisting)
        close nt held)

/// The root of a grant stays while the grant does, even with no handle open.
let grantRoots () =
    onVolume (fun _ volume nt files ->
        VfsScope.mkdir files "ROOT" |> scoped "make the root"
        let narrow = connectAt "\\ROOT" volume 2UL
        denied "delete a granted root" (VfsScope.delete files "ROOT")
        NtFileService.revoke narrow
        VfsScope.delete files "ROOT" |> scoped "delete after revoke"
        status "root is gone" objectNameNotFound (tryOpen nt "ROOT" 0u shareAll openExisting))

for name, test in
    [ "share modes", shareModes
      "volume isolation", isolation
      "range locks", locks
      "oplocks", oplocks
      "streams", streams
      "deletion", deletion
      "grant roots", grantRoots ] do
    test ()
    printfn "ok: %s" name
printfn "NT provider sharing: all passed"

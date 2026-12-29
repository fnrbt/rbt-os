// Run: dotnet fsi --define:HOST_TEST --exec scripts/storage/test_cow_document.fsx
//
// Scoped documents, drafts, save targets, open files and blobs over a real CowFs
// volume, on a RAM disk with a volatile cache and injected write and flush faults.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"

open System
open System.Text

// VfsScope stays qualified: its Ok would shadow the Result.Ok that devices return.
let ok what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: unexpected %A" what e

let expectOne what (wanted: VfsScope.ScopeError list) (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Ok _ -> failwithf "%s: expected %A, got success" what wanted
    | VfsScope.Err e -> if not (List.contains e wanted) then failwithf "%s: expected %A, got %A" what wanted e
let expect what want result = expectOne what [ want ] result

/// For refusals whose exact code is not part of the contract. None of them may
/// claim that the outcome is unknown.
let rejected what (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Ok _ -> failwithf "%s: unexpectedly succeeded" what
    | VfsScope.Err VfsScope.Uncertain -> failwithf "%s: refusal reported as uncertain" what
    | VfsScope.Err _ -> ()

let bind (next: 'a -> VfsScope.ScopeResult<'b>) (result: VfsScope.ScopeResult<'a>) : VfsScope.ScopeResult<'b> =
    match result with
    | VfsScope.Ok value -> next value
    | VfsScope.Err e -> VfsScope.Err e

let good what (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: unexpected %A" what e

let same what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    same (what + " length") expected.Length actual.Length
    match Seq.tryFindIndex id (Seq.map2 (<>) expected actual) with
    | Some i -> failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]
    | None -> ()

let ascii (s: string) = Encoding.ASCII.GetBytes s
let u16 (s: string) = Encoding.Unicode.GetBytes s
let at (path: string) = path.Split '/'
let zeros n : byte[] = Array.zeroCreate n
/// Never zero, so stale data cannot pass for a hole.
let pattern seed n = Array.init n (fun i -> byte (1 + (i * 31 + i / 256 * 7 + seed) % 255))

// ---- Device ----

type Step = Write | Flush
/// Succeed, fail without effect, or take effect but lose the acknowledgement.
type Outcome = Pass | Drop | Land

type Disk(image: Map<int64, byte[]>) =
    let page = 4096
    let mutable cache = image
    let mutable durable = image
    let mutable writes = 0
    let mutable flushes = 0
    let mutable hook : Step -> int -> Outcome = fun _ _ -> Pass
    let run op count effect : Result<unit, BlockClient.BlockError> =
        match hook op count with
        | Pass ->
            effect ()
            Ok ()
        | Drop -> Error BlockClient.IoError
        | Land ->
            effect ()
            Error BlockClient.IoError
    /// Ask `next` about every later write and flush, each counted from one.
    member _.Arm(next: Step -> int -> Outcome) =
        writes <- 0
        flushes <- 0
        hook <- next
    member _.Writes = writes
    member _.Cache = cache
    member _.Durable = durable
    member _.Device : BlockClient.Device =
        { Capacity = 4096L
          BlockSize = page
          Writable = true
          IsLive = fun () -> true
          Read = fun index data ->
            match Map.tryFind index cache with
            | Some block -> Array.blit block 0 data 0 page
            | None -> Array.fill data 0 page 0uy
            Ok ()
          Write = fun index data ->
            writes <- writes + 1
            run Write writes (fun () -> cache <- Map.add index (Array.copy data) cache)
          Flush = fun () ->
            flushes <- flushes + 1
            run Flush flushes (fun () -> durable <- cache) }

let fresh () =
    let disk = Disk(Map.empty)
    disk, CowFs.format disk.Device |> ok "format"
let mount image = CowFs.openVolume (Disk(image).Device) |> ok "mount"

// ---- The volume, behind the back of the scoped handles ----

let read volume body = CowFs.atomic volume false body
let edit volume body = CowFs.atomic volume true body
let write volume stream offset data = edit volume (fun tx -> CowFs.writeStream tx stream offset data) |> good "write stream"
let load volume stream count = read volume (fun tx -> CowFs.readStream tx stream 0L count) |> good "read stream"
let idOf volume name : int64 =
    (read volume (fun tx -> CowFs.lookupEntry tx CowFs.rootId (u16 name) id) |> good "lookup" |> Option.get).Info.Id
let put volume path data = CowFs.writeFile volume (at path) data |> ok ("write " + path)
let get volume path = CowFs.readFile volume (at path) |> ok ("read " + path)
let find volume path =
    match CowFs.readFile volume (at path) with
    | VfsScope.Ok data -> Some data
    | VfsScope.Err VfsScope.NotFound -> None
    | VfsScope.Err e -> failwithf "find %s: %A" path e
let addStream volume file name data : int64 =
    let stream = (edit volume (fun tx -> CowFs.createStream tx file (u16 name) id) |> good "create stream").Id
    write volume stream 0L data
    stream

// ---- Scoped handles ----

let holder = 7L
let unlimited = Int64.MaxValue
let issueFrom provider rights = VfsScope.issueRootGrant provider holder "" rights unlimited Int32.MaxValue |> ok "grant"
let issue volume = issueFrom (CowFs.provider volume) VfsScope.ReadWrite
let openDoc grant path = VfsScope.openDocument grant holder path VfsScope.ReadWrite |> ok ("open document " + path)
let readDoc doc count = VfsScope.readDocument doc 0L count
let tryTarget grant path mode = VfsScope.openSaveTarget grant holder path mode
let draftOf doc = VfsScope.beginDraft doc |> ok "begin draft"
/// Make `data` the whole content of the draft.
let fill draft (data: byte[]) =
    VfsScope.truncateDraft draft 0L |> ok "clear draft"
    VfsScope.writeDraft draft 0L data |> ok "write draft"
let drafted doc data =
    let draft = draftOf doc
    fill draft data
    draft
let commit what draft = VfsScope.commitDraft draft |> ok what
/// A refused commit, after which the caller gives up its draft.
let conflicts what draft =
    expect what VfsScope.Conflict (VfsScope.commitDraft draft)
    VfsScope.abortDraft draft

// ---- Drafts ----

let sparse () =
    let disk, volume = fresh ()
    let four, far = 1L <<< 32, (5L <<< 30) + 123L
    let head, tail = pattern 1 9000, pattern 3 5000
    put volume "f" head
    let grant = issue volume
    let allocated = GC.GetAllocatedBytesForCurrentThread()
    disk.Arm(fun _ _ -> Pass)

    let draft = draftOf (openDoc grant "f")
    // Growing after a cut must not bring back the bytes of the original.
    VfsScope.truncateDraft draft 100L |> ok "shrink"
    VfsScope.truncateDraft draft far |> ok "grow"
    let middle = pattern 2 10
    VfsScope.writeDraft draft (four - 5L) middle |> ok "write across 4 GiB"
    VfsScope.writeDraft draft four [| 201uy |] |> ok "overwrite the overlay"
    middle.[5] <- 201uy
    VfsScope.writeDraft draft far tail |> ok "write tail"
    let check what (window: int64 -> int -> VfsScope.ScopeResult<byte[]>) =
        for offset, expected in
            [ 90L, Array.append (Array.sub head 90 10) (zeros 10)
              8000L, zeros 20
              four - 10L, Array.concat [ zeros 5; middle; zeros 5 ]
              far - 5L, Array.append (zeros 5) tail ] do
            sameBytes (sprintf "%s at %d" what offset) expected (window offset expected.Length |> ok what)
    check "draft" (VfsScope.readDraft draft)
    sameBytes "file before the commit" head (get volume "f")
    commit "sparse commit" draft
    check "document" (VfsScope.readDocument (openDoc grant "f"))
    let cold = mount disk.Durable
    check "remounted file" (CowFs.readRange cold (at "f"))
    let stat : VfsScope.Stat = CowFs.stat cold (at "f") |> ok "stat"
    same "sparse size" (far + int64 tail.Length) stat.Size

    // The 5 GiB of holes were neither built in memory nor written out.
    let used = GC.GetAllocatedBytesForCurrentThread() - allocated
    if used > (256L <<< 20) then failwithf "a sparse draft allocated %d bytes" used
    if disk.Writes > 200 then failwithf "a sparse draft wrote %d pages" disk.Writes

let staleness () =
    let _, primary = fresh ()
    let bytes = pattern 1 6000
    let name = ascii "branch"
    let volume = CowFs.createRoot primary name |> ok "branch"
    let other = CowFs.openRoot primary name |> ok "second view"
    let grant = issue volume
    let changes : (string * (int64 -> unit)) list =
        [ "equal bytes", (fun file -> write other file 0L bytes)
          "changed and changed back", (fun file ->
            write other file 0L [| 0uy |]
            write other file 0L bytes)
          "zeroRange", (fun file -> edit other (fun tx -> CowFs.zeroRange tx file 10L 20L) |> good "zero")
          "resizeStream", (fun file -> edit other (fun tx -> CowFs.resizeStream tx file 5000L) |> good "resize")
          "path writeFile", (fun _ -> put other "f" bytes) ]
    for what, change in changes do
        put volume "f" bytes
        let doc = openDoc grant "f"
        let draft = drafted doc (ascii "stale")
        change (idOf volume "f")
        let current = get volume "f"
        expect (what + ": stale read") VfsScope.Changed (readDoc doc 10)
        conflicts (what + ": stale draft") draft
        sameBytes (what + ": kept") current (get volume "f")
        VfsScope.closeDocument doc

    // A transaction which rolled back changed nothing.
    put volume "f" bytes
    let doc = openDoc grant "f"
    let draft = drafted doc (ascii "valid")
    let file = idOf volume "f"
    let undone : Result<unit, VfsScope.ScopeError> =
        edit other (fun tx ->
            CowFs.writeStream tx file 0L [| 0uy |] |> good "write to roll back"
            Error VfsScope.Denied)
    same "rolled back" (Error VfsScope.Denied) undone
    sameBytes "read after rollback" bytes (readDoc doc bytes.Length |> ok "read after rollback")
    let rival = drafted (openDoc grant "f") (ascii "rival")
    commit "commit after rollback" draft
    sameBytes "document follows its own commit" (ascii "valid") (readDoc doc 5 |> ok "read own commit")
    conflicts "second editor" rival
    VfsScope.abortDraft (drafted doc (ascii "aborted"))
    sameBytes "abort leaves the file" (ascii "valid") (get other "f")

let bounds () =
    let _, volume = fresh ()
    CowFs.mkdir volume (at "app") |> ok "mkdir"
    let base' = pattern 1 50
    put volume "app/f" base'
    let grant = issue volume
    let small = VfsScope.narrow grant holder "app" VfsScope.ReadWrite 100L 5 |> ok "narrow"
    let doc = openDoc small "f"
    let refused what want (change: VfsScope.Draft -> VfsScope.ScopeResult<unit>) =
        let draft = draftOf doc
        let result = change draft |> bind (fun () -> VfsScope.commitDraft draft)
        match want with
        | Some e -> expect what e result
        | None -> rejected what result
        VfsScope.abortDraft draft
        sameBytes (what + " changes nothing") base' (get volume "app/f")
    refused "write over quota" (Some VfsScope.QuotaExceeded) (fun d -> VfsScope.writeDraft d 50L (pattern 2 51))
    refused "sparse growth over quota" (Some VfsScope.QuotaExceeded) (fun d -> VfsScope.truncateDraft d 101L)
    refused "negative write" None (fun d -> VfsScope.writeDraft d -1L [| 1uy |])
    refused "overflowing write" None (fun d -> VfsScope.writeDraft d Int64.MaxValue [| 1uy |])
    refused "negative size" None (fun d -> VfsScope.truncateDraft d -1L)
    rejected "blob over its limit" (VfsScope.importBlob small holder "f" 49)
    let draft = draftOf doc
    VfsScope.writeDraft draft 50L (pattern 2 50) |> ok "write up to quota"
    commit "commit up to quota" draft
    let full = Array.append base' (pattern 2 50)
    sameBytes "filled quota" full (get volume "app/f")

    // Revoking an ancestor ends every handle beneath it, and no others.
    let leaf = VfsScope.narrow small holder "" VfsScope.ReadWrite 100L 5 |> ok "narrow again"
    let doc = openDoc leaf "f"
    let draft = drafted doc (ascii "late")
    let file = VfsScope.openFile leaf holder "f" |> ok "open file"
    let target = tryTarget leaf "f" VfsScope.ReplaceExisting |> ok "save target"
    let unrelated = openDoc (issue volume) "app/f"
    VfsScope.revoke grant
    expect "revoked document" VfsScope.Revoked (readDoc doc 1)
    expect "revoked draft" VfsScope.Revoked (VfsScope.commitDraft draft)
    expect "revoked file" VfsScope.Revoked (VfsScope.readOpenFile file 0L 1)
    expect "revoked target" VfsScope.Revoked (VfsScope.beginSave target)
    sameBytes "unrelated grant" full (readDoc unrelated 100 |> ok "unrelated grant")

// ---- Objects and names ----

let names () =
    let _, volume = fresh ()
    CowFs.mkdir volume (at "app") |> ok "mkdir"
    put volume "app/a" (ascii "original")
    let grant = VfsScope.narrow (issue volume) holder "app" VfsScope.ReadWrite unlimited Int32.MaxValue |> ok "narrow"
    let doc = openDoc grant "a"
    let draft = drafted doc (ascii "edited")
    VfsScope.rename grant "a" "b" |> ok "rename"
    VfsScope.write grant "a" (ascii "impostor") |> ok "reuse the name"
    sameBytes "read after rename" (ascii "original") (readDoc doc 8 |> ok "read after rename")
    commit "commit after rename" draft
    sameBytes "renamed object" (ascii "edited") (get volume "app/b")
    sameBytes "impostor" (ascii "impostor") (get volume "app/a")

    let draft = drafted (openDoc grant "b") (ascii "escaped")
    CowFs.rename volume (at "app/b") (at "outside") |> ok "move out of scope"
    rejected "commit out of scope" (VfsScope.commitDraft draft)
    sameBytes "object out of scope" (ascii "edited") (get volume "outside")

let links () =
    let _, volume = fresh ()
    let grant = issue volume
    let prepare () =
        put volume "f" (ascii "original")
        let doc = openDoc grant "f"
        doc, drafted doc (ascii "edited"), idOf volume "f"
    let link file = edit volume (fun tx -> CowFs.linkObject tx file CowFs.rootId (u16 "alias") id false) |> good "link"
    let unlinkAlias () = edit volume (fun tx -> CowFs.unlinkEntry tx CowFs.rootId (u16 "alias") id) |> good "unlink alias"

    // The other name may lie outside the scope, so it must not be written through.
    let doc, draft, file = prepare ()
    link file
    rejected "commit while aliased" (VfsScope.commitDraft draft)
    sameBytes "aliased object" (ascii "original") (load volume file 100)
    VfsScope.abortDraft draft
    VfsScope.closeDocument doc
    unlinkAlias ()

    let doc, draft, file = prepare ()
    link file
    write volume file 0L (ascii "ORIGINAL")
    unlinkAlias ()
    conflicts "written through a former alias" draft
    sameBytes "alias write" (ascii "ORIGINAL") (get volume "f")
    VfsScope.closeDocument doc

    let doc, draft, file = prepare ()
    CowFs.retain volume file
    CowFs.unlink volume (at "f") |> ok "remove the last link"
    rejected "commit into an orphan" (VfsScope.commitDraft draft)
    sameBytes "orphan" (ascii "original") (load volume file 100)
    same "name stays gone" None (find volume "f")
    VfsScope.abortDraft draft
    VfsScope.closeDocument doc
    CowFs.release volume file |> good "release"
    same "orphan is freed" (Error VfsScope.NotFound) (read volume (fun tx -> CowFs.info tx file))

let handles () =
    let _, volume = fresh ()
    let v1, v2, v3 = pattern 1 5000, pattern 2 5000, pattern 3 5000
    put volume "f" v1
    let old = idOf volume "f"
    let grant = issue volume
    let doc = openDoc grant "f"
    let file = VfsScope.openFile grant holder "f" |> ok "open file"
    let blob = VfsScope.importBlob grant holder "f" 5000 |> ok "import blob"
    let readFile what expected = sameBytes what expected (VfsScope.readOpenFile file 0L 5000 |> ok what)
    let readBlob what = sameBytes what v1 (VfsScope.readBlob blob 0L 5000 |> ok what)
    readFile "file at first" v1
    commit "edit in place" (drafted doc v2)
    same "an edit keeps the object" old (idOf volume "f")
    readFile "file follows its object" v2
    readBlob "blob is fixed"

    let stale = drafted (openDoc grant "f") (ascii "stale")
    let target = tryTarget grant "f" VfsScope.ReplaceExisting |> ok "save target"
    let save = VfsScope.beginSave target |> ok "begin save"
    fill save v3
    commit "replace" save
    VfsScope.closeSaveTarget target
    same "a replacement is a new object" false (old = idOf volume "f")
    readFile "file keeps the replaced object" v2
    readBlob "blob after replacement"
    conflicts "document of the replaced object" stale
    sameBytes "replacement" v3 (get volume "f")

let orphans () =
    let _, volume = fresh ()
    put volume "f" (ascii "old")
    let old = idOf volume "f"
    let grant = issue volume
    let doc = openDoc grant "f"
    let file = VfsScope.openFile grant holder "f" |> ok "open file"
    let target = tryTarget grant "f" VfsScope.ReplaceExisting |> ok "save target"
    let save = VfsScope.beginSave target |> ok "begin save"
    fill save (ascii "new")
    commit "replace" save
    VfsScope.closeSaveTarget target
    VfsScope.closeDocument doc
    sameBytes "still retained" (ascii "old") (VfsScope.readOpenFile file 0L 3 |> ok "read retained")
    same "no links left" 0 (read volume (fun tx -> CowFs.info tx old) |> good "orphan").Links
    VfsScope.closeOpenFile file
    same "freed by the last close" (Error VfsScope.NotFound) (read volume (fun tx -> CowFs.info tx old))
    sameBytes "replacement survives" (ascii "new") (get volume "f")

let targets () =
    let _, volume = fresh ()
    let grant = issue volume
    let start path mode data =
        let save = tryTarget grant path mode |> bind VfsScope.beginSave |> ok "begin save"
        fill save data
        save
    let first = start "new" VfsScope.CreateOnly (ascii "first")
    let second = start "new" VfsScope.CreateOnly (ascii "second")
    same "nothing before the commit" None (find volume "new")
    commit "create" first
    expectOne "lost creation race" [ VfsScope.Conflict; VfsScope.AlreadyExists ] (VfsScope.commitDraft second)
    sameBytes "winner of the race" (ascii "first") (get volume "new")

    // Approval covers the file as it was, not whatever later has its name.
    let changes : (string * (unit -> unit)) list =
        [ "rewritten", (fun () -> write volume (idOf volume "f") 0L (ascii "approved"))
          "substituted", (fun () ->
            put volume "other" (ascii "impostor")
            CowFs.replace volume (at "other") (at "f") |> ok "substitute") ]
    for what, change in changes do
        put volume "f" (ascii "approved")
        let save = start "f" VfsScope.ReplaceExisting (ascii "replacement")
        change ()
        let current, currentId = get volume "f", idOf volume "f"
        conflicts (what + " after approval") save
        sameBytes (what + " file is kept") current (get volume "f")
        same (what + " object is kept") currentId (idOf volume "f")

    // The same unchanged object came back, but its slot was vacated meanwhile.
    // Only the approval is tied to the slot; a document follows its object.
    put volume "f" (ascii "approved")
    let approved = idOf volume "f"
    let doc = openDoc grant "f"
    let pending = drafted doc (ascii "edited")
    let save = start "f" VfsScope.ReplaceExisting (ascii "replacement")
    CowFs.rename volume (at "f") (at "away") |> ok "move away"
    CowFs.rename volume (at "away") (at "f") |> ok "move back"
    same "the same object is back" approved (idOf volume "f")
    conflicts "moved away and back" save
    same "moved object is kept" approved (idOf volume "f")
    sameBytes "moved file is kept" (ascii "approved") (get volume "f")
    sameBytes "document outlives the moves" (ascii "approved") (readDoc doc 100 |> ok "read after moves")
    commit "edit outlives the moves" pending
    sameBytes "edited after the moves" (ascii "edited") (get volume "f")
    VfsScope.closeDocument doc

    // An absent name is approved in one directory, not in its successor.
    CowFs.mkdir volume (at "d") |> ok "mkdir"
    let parent = idOf volume "d"
    let save = start "d/new" VfsScope.CreateOnly (ascii "created")
    CowFs.unlink volume (at "d") |> ok "remove parent"
    CowFs.mkdir volume (at "d") |> ok "recreate parent"
    same "the parent is another object" false (parent = idOf volume "d")
    expectOne "create in a recreated parent" [ VfsScope.Revoked; VfsScope.Conflict ] (VfsScope.commitDraft save)
    VfsScope.abortDraft save
    same "recreated parent stays empty" [||] (CowFs.list volume (at "d") |> ok "list parent")

    // Other names in the same directory are not part of either approval.
    for name in [ "f"; "edited"; "moved"; "removed" ] do put volume ("d/" + name) (ascii "old")
    let replacing = start "d/f" VfsScope.ReplaceExisting (ascii "replaced")
    let creating = start "d/new" VfsScope.CreateOnly (ascii "created")
    put volume "d/added" (ascii "added")
    put volume "d/edited" (ascii "changed")
    CowFs.rename volume (at "d/moved") (at "d/renamed") |> ok "rename sibling"
    CowFs.unlink volume (at "d/removed") |> ok "remove sibling"
    CowFs.mkdir volume (at "d/sub") |> ok "make sibling directory"
    commit "replace beside changed siblings" replacing
    commit "create beside changed siblings" creating
    for name, data in
        [ "f", "replaced"
          "new", "created"
          "added", "added"
          "edited", "changed"
          "renamed", "old" ] do
        sameBytes ("sibling " + name) (ascii data) (get volume ("d/" + name))

// ---- Named streams ----

let streams () =
    let _, volume = fresh ()
    put volume "f" (ascii "default")
    let file = idOf volume "f"
    let stream = addStream volume file "s" (ascii "stream")
    rejected "missing stream" (CowFs.streamProvider volume (at "f") (u16 "none"))
    let grant = issueFrom (CowFs.streamProvider volume (at "f") (u16 "s") |> ok "stream provider") VfsScope.ReadWrite
    let caps = VfsScope.documentCapabilities grant "stream" |> ok "stream capabilities"
    same "stream capabilities" (true, true, false, false)
        (caps.ReadDocument, caps.EditDocument, caps.CreateTarget, caps.ReplaceTarget)
    for name in [ "s"; "f" ] do
        rejected ("exposed name " + name) (VfsScope.openDocument grant holder name VfsScope.ReadOnly)
    rejected "stream save target" (tryTarget grant "stream" VfsScope.ReplaceExisting)
    rejected "new stream target" (tryTarget grant "new" VfsScope.CreateOnly)

    // Neither kind of stream disturbs documents of the other.
    let files = issue volume
    let doc = openDoc grant "stream"
    let draft = drafted doc (ascii "edited")
    let whole = drafted (openDoc files "f") (ascii "DEFAULT")
    write volume file 0L (ascii "changed")
    sameBytes "stream after a default change" (ascii "stream") (readDoc doc 6 |> ok "read stream")
    conflicts "default draft" whole
    let whole = drafted (openDoc files "f") (ascii "DEFAULT")

    // Both names now lead elsewhere; the document stays with its stream.
    let moveTo name = edit volume (fun tx -> CowFs.moveStream tx file (u16 "s") (u16 name) id false) |> good "move stream"
    moveTo "t"
    let reused = addStream volume file "s" (ascii "reused")
    commit "commit after stream rename" draft
    sameBytes "renamed stream" (ascii "edited") (load volume stream 100)
    commit "default after a stream commit" whole
    sameBytes "default stream" (ascii "DEFAULT") (get volume "f")
    CowFs.rename volume (at "f") (at "g") |> ok "rename owner"
    put volume "f" (ascii "impostor")
    addStream volume (idOf volume "f") "s" (ascii "impostor") |> ignore
    VfsScope.closeDocument doc
    let doc = openDoc grant "stream"
    sameBytes "provider follows its stream" (ascii "edited") (readDoc doc 6 |> ok "read renamed stream")

    let draft = drafted doc (ascii "detached")
    CowFs.retain volume stream
    edit volume (fun tx -> CowFs.unlinkStream tx file (u16 "t") id) |> good "unlink stream"
    let next = addStream volume file "t" (ascii "next")
    conflicts "detached stream" draft
    rejected "open a detached stream" (VfsScope.openDocument grant holder "stream" VfsScope.ReadWrite)
    sameBytes "detached data" (ascii "edited") (load volume stream 100)
    VfsScope.closeDocument doc
    CowFs.release volume stream |> good "release stream"
    same "stream is freed" (Error VfsScope.NotFound) (read volume (fun tx -> CowFs.streamInfo tx stream))
    sameBytes "reused old name" (ascii "reused") (load volume reused 100)
    sameBytes "reused new name" (ascii "next") (load volume next 100)

// ---- Roots ----

let roots () =
    let _, volume = fresh ()
    put volume "f" (ascii "base")
    let grant = issue volume
    let caps = VfsScope.documentCapabilities grant "f" |> ok "capabilities"
    same "writable capabilities" (true, true, true, true, true)
        (caps.OpenFile, caps.ImportBlob, caps.ReadDocument, caps.EditDocument, caps.ReplaceTarget)
    let snap = CowFs.snapshot volume (ascii "snap") |> ok "snapshot"
    let branch = CowFs.clone volume (ascii "branch") |> ok "branch"
    let readOnly = issueFrom (CowFs.provider volume) VfsScope.ReadOnly
    // Storage which cannot be written is not the same refusal as a grant which forbids it.
    for what, sealed', refusal in
        [ "snapshot", issue snap, VfsScope.Unsupported
          "read-only grant", readOnly, VfsScope.Denied ] do
        let caps = VfsScope.documentCapabilities sealed' "f" |> ok what
        same (what + " capabilities") (true, true, true, false, false, false)
            (caps.OpenFile, caps.ImportBlob, caps.ReadDocument, caps.EditDocument, caps.CreateTarget, caps.ReplaceTarget)
        expect (what + " edit") refusal (VfsScope.openDocument sealed' holder "f" VfsScope.ReadWrite)
        expect (what + " save") refusal (tryTarget sealed' "f" VfsScope.ReplaceExisting)

    // The three roots share an object id, but no changes.
    let frozen = VfsScope.openDocument (issue snap) holder "f" VfsScope.ReadOnly |> ok "snapshot document"
    let draft = drafted (openDoc grant "f") (ascii "main")
    let branched = drafted (openDoc (issue branch) "f") (ascii "side")
    same "shared object id" (idOf volume "f") (idOf branch "f")
    commit "commit in branch" branched
    commit "commit in primary" draft
    sameBytes "primary" (ascii "main") (get volume "f")
    sameBytes "branch" (ascii "side") (get branch "f")
    sameBytes "snapshot" (ascii "base") (readDoc frozen 4 |> ok "read snapshot")

    // A new root with the same name, object id and bytes is still another root.
    let create () =
        let root = CowFs.createRoot volume (ascii "root") |> ok "create root"
        put root "f" (ascii "same")
        root
    let root = create ()
    let firstId = idOf root "f"
    let stale = issue root
    let doc = openDoc stale "f"
    let draft = drafted doc (ascii "ghost")
    CowFs.dropRoot volume (ascii "root") |> ok "drop root"
    let again = create ()
    same "object id is reused" firstId (idOf again "f")
    expect "document of a dropped root" VfsScope.Revoked (readDoc doc 4)
    expect "draft of a dropped root" VfsScope.Revoked (VfsScope.commitDraft draft)
    expect "grant on a dropped root" VfsScope.Revoked (VfsScope.openDocument stale holder "f" VfsScope.ReadOnly)
    sameBytes "recreated root" (ascii "same") (get again "f")

// ---- Failures ----

/// A commit flushes its pages, writes the superblock and flushes again. The
/// volume is formatted, not mounted, so no commit has an extra leading flush.
let failures () =
    let before, after = pattern 1 6000, pattern 2 9000
    let failAt step count outcome : VfsScope.Grant -> Step -> int -> Outcome =
        fun _ op n -> if op = step && n = count then outcome else Pass
    let revokeAtFlush (grant: VfsScope.Grant) op n =
        if op = Flush && n = 1 then VfsScope.revoke grant
        Pass
    // The last item tells whether the new state became durable.
    let faults =
        [ "revoked at the first flush", revokeAtFlush, VfsScope.Revoked, false
          "failed first write", failAt Write 1 Drop, VfsScope.BackendError, false
          "failed first flush", failAt Flush 1 Drop, VfsScope.BackendError, false
          "lost second flush", failAt Flush 2 Drop, VfsScope.Uncertain, false
          "unacknowledged second flush", failAt Flush 2 Land, VfsScope.Uncertain, true ]
    for kind in [ "edit"; "replace"; "create" ] do
        for fault, hook, want, landed in faults do
            let what = kind + ", " + fault
            let disk, volume = fresh ()
            put volume "f" before
            let path = if kind = "create" then "new" else "f"
            let old = find volume path
            let grant = issue volume
            let doc = openDoc grant "f"
            let start () =
                let begun =
                    match kind with
                    | "edit" -> VfsScope.beginDraft doc
                    | "replace" -> tryTarget grant path VfsScope.ReplaceExisting |> bind VfsScope.beginSave
                    | _ -> tryTarget grant path VfsScope.CreateOnly |> bind VfsScope.beginSave
                let draft = ok (what + ": begin") begun
                fill draft after
                draft
            let draft = start ()
            disk.Arm(hook grant)
            expect what want (VfsScope.commitDraft draft)
            disk.Arm(fun _ _ -> Pass)
            same (what + ": cold remount") (if landed then Some after else old) (find (mount disk.Durable) path)
            if want <> VfsScope.Uncertain then
                same (what + ": live volume") old (find volume path)
                same (what + ": nothing was published") old (find (mount disk.Cache) path)
            if want = VfsScope.BackendError then
                VfsScope.abortDraft draft
                sameBytes (what + ": document stays valid") before (readDoc doc before.Length |> ok what)
                commit (what + ": retry") (start ())
                same (what + ": retried") (Some after) (find (mount disk.Durable) path)

for name, test in
    [ "sparse drafts", sparse
      "stale documents", staleness
      "bounds and revocation", bounds
      "renames", names
      "hard links", links
      "files and blobs", handles
      "orphans", orphans
      "save targets", targets
      "named streams", streams
      "roots", roots
      "failures", failures ] do
    test ()
    printfn "ok %s" name
printfn "CowFs documents: PASS"

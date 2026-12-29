#load "../../lib/storage/VfsScope.fs"
open System
open System.Text
open VfsScope

// Documents, save targets, live files and blobs over the real memory provider.
let mutable checks = 0
let mutable failures = 0
let equal what (want: 'a) (got: 'a) =
    checks <- checks + 1
    if got <> want then failwithf "%s: expected %A, got %A" what want got
let ok what (result: ScopeResult<'a>) : 'a =
    match result with
    | Ok value -> value
    | Err e -> failwithf "%s: unexpected %A" what e
let err what want (result: ScopeResult<'a>) =
    match result with
    | Err e -> equal what want e
    | Ok _ -> failwithf "%s: expected %A, got success" what want
/// The call must fail; which error it reports is not part of the contract.
let refused what (result: ScopeResult<'a>) =
    checks <- checks + 1
    match result with
    | Err _ -> ()
    | Ok _ -> failwithf "%s: expected a refusal" what
let bind f result = match result with Ok value -> f value | Err e -> Err e
let test name (body: unit -> unit) =
    try body ()
    with e ->
        failures <- failures + 1
        eprintfn "FAIL: %s: %s" name e.Message

let bytes (s: string) = Encoding.ASCII.GetBytes s
let text (data: byte[]) = Encoding.ASCII.GetString data
let quota = 1L <<< 40
let grantOn provider holder = ok "root grant" (issueRootGrant provider holder "" ReadWrite quota 100)
let fresh () = grantOn (createMemProvider ()) 1L
let put g path s = ok ("write " + path) (write g path (bytes s))
let same what want g path = equal what want (text (ok what (read g path)))
let openRw g path = ok ("open " + path) (openDocument g 1L path ReadWrite)
let docText doc = text (ok "read document" (readDocument doc 0L 100))
let draftText draft = text (ok "read draft" (readDraft draft 0L 100))
let edit draft offset s = ok "write draft" (writeDraft draft offset (bytes s))
let stage doc s =
    let draft = ok "begin draft" (beginDraft doc)
    edit draft 0L s
    draft
let target g path mode = ok ("target " + path) (openSaveTarget g 1L path mode)
let stageSave t s =
    let draft = ok "begin save" (beginSave t)
    edit draft 0L s
    draft

test "sparse files" (fun () ->
    let g = fresh ()
    put g "f" "head"
    let doc = openRw g "f"
    let far = 5L <<< 30
    let before = GC.GetAllocatedBytesForCurrentThread ()
    let draft = ok "begin" (beginDraft doc)
    edit draft far "tail"
    equal "draft size" (far + 4L) (ok "draft size" (draftSize draft))
    equal "draft suffix" "\000\000tail" (text (ok "suffix" (readDraft draft (far - 2L) 100)))
    equal "draft hole" (Array.zeroCreate 8) (ok "hole" (readDraft draft (3L <<< 30) 8))
    equal "original size" 4L (ok "original size" (documentSize doc))
    ok "commit" (commitDraft draft)
    equal "committed size" (far + 4L) (ok "size" (documentSize doc))
    equal "committed suffix" "il" (text (ok "suffix" (readDocument doc (far + 2L) 100)))
    equal "committed head" "head\000\000" (text (ok "head" (readDocument doc 0L 6)))
    let save = stageSave (target g "new" CreateOnly) ""
    edit save far "end"
    ok "commit save" (commitDraft save)
    equal "saved suffix" "\000end" (text (ok "saved" (readRange g "new" (far - 1L) 100)))
    let used = GC.GetAllocatedBytesForCurrentThread () - before
    equal "no whole-file buffers" true (used < (64L <<< 20)))

test "overlap, byte ownership and isolation" (fun () ->
    let g = fresh ()
    put g "f" "0123456789"
    let doc = openRw g "f"
    let draft = ok "begin" (beginDraft doc)
    let source = bytes "AAAA"
    ok "write" (writeDraft draft 2L source)
    source.[0] <- 0uy
    edit draft 4L "BBBB"
    edit draft 3L "C"
    equal "overlay" "01ACBBBB89" (draftText draft)
    (ok "draft copy" (readDraft draft 0L 10)).[0] <- 0uy
    (ok "document copy" (readDocument doc 0L 10)).[0] <- 0uy
    equal "draft bytes owned" "01ACBBBB89" (draftText draft)
    equal "document isolated" "0123456789" (docText doc)
    same "file isolated" "0123456789" g "f"
    ok "commit" (commitDraft draft)
    same "published" "01ACBBBB89" g "f"
    refused "commit twice" (commitDraft draft)
    refused "write after commit" (writeDraft draft 0L [| 1uy |])
    equal "originating document advances" "01ACBBBB89" (docText doc)
    ok "second edit" (commitDraft (stage doc "zz"))
    same "second edit published" "zzACBBBB89" g "f")

test "truncate and regrow" (fun () ->
    let g = fresh ()
    put g "f" "abcdef"
    let draft = ok "begin" (beginDraft (openRw g "f"))
    edit draft 3L "XYZ"
    ok "shrink" (truncateDraft draft 2L)
    ok "grow" (truncateDraft draft 5L)
    equal "regrown" "ab\000\000\000" (draftText draft)
    edit draft 4L "!"
    ok "commit" (commitDraft draft)
    same "regrown file" "ab\000\000!" g "f")

test "revisions" (fun () ->
    let g = fresh ()
    put g "f" "aaaa"
    let doc = openRw g "f"
    let other = openRw g "f"
    let frozen = ok "delegate" (delegateDocument doc 9L ReadOnly)
    equal "delegate identity" (9L, ReadOnly) (documentHolder frozen, documentRights frozen)
    refused "delegate cannot edit" (beginDraft frozen)
    refused "delegate cannot gain rights" (delegateDocument frozen 10L ReadWrite)
    equal "delegate reads" "aaaa" (docText frozen)
    let first, second = stage doc "bbbb", stage doc "cccc"
    ok "first commit" (commitDraft first)
    err "stale draft" Conflict (commitDraft second)
    equal "parent advances" "bbbb" (docText doc)
    err "delegate frozen" Changed (readDocument frozen 0L 4)
    err "other document pinned" Changed (readDocument other 0L 4)
    err "empty read checks revision" Changed (readDocument other 0L 0)
    same "winner kept" "bbbb" g "f"
    // Same-size and even same-content ordinary writes are new revisions.
    for change in [ (fun () -> put g "f" "dddd")
                    (fun () -> put g "f" "dddd")
                    (fun () -> ok "range write" (writeRange g "f" 1L (bytes "e")) |> ignore)
                    (fun () -> ok "delete" (delete g "f"); put g "f" "dddd") ] do
        let doc = openRw g "f"
        let draft = stage doc "zzzz"
        change ()
        let now = text (ok "read" (read g "f"))
        err "stale read" Changed (readDocument doc 0L 4)
        err "stale commit" Conflict (commitDraft draft)
        same "ordinary write kept" now g "f")

test "conflicted draft recovery" (fun () ->
    let g = fresh ()
    /// Staged: [1, 2), [4, 10) and [14, 15). Original: 0 and [2, 4). Hole: [10, 14).
    let conflicted () =
        put g "f" "0123456789"
        let doc = openRw g "f"
        let draft = ok "begin" (beginDraft doc)
        edit draft 1L "X"
        edit draft 4L "STAGED"
        edit draft 14L "!"
        put g "f" "abcdefghij"
        err "validated before commit" Changed (readDraft draft 4L 6)
        err "commit" Conflict (commitDraft draft)
        doc, draft
    let _, draft = conflicted ()
    let recovers () =
        equal "size kept" 15L (ok "size" (draftSize draft))
        equal "staged and hole" "STAGED\000\000\000\000!" (text (ok "tail" (readDraft draft 4L 100)))
    recovers ()
    equal "inside a span" "TAG" (text (ok "inside" (readDraft draft 5L 3)))
    equal "single byte span" "X" (text (ok "single" (readDraft draft 1L 1)))
    equal "hole only" "\000\000" (text (ok "hole" (readDraft draft 11L 2)))
    equal "empty window" "" (text (ok "empty" (readDraft draft 0L 0)))
    for offset, len in [ 0L, 100; 0L, 1; 0L, 2; 1L, 2; 1L, 5; 2L, 1; 3L, 2 ] do
        err (sprintf "needs original %d+%d" offset len) Changed (readDraft draft offset len)
    (ok "copy" (readDraft draft 4L 6)).[0] <- 0uy
    err "retry" Conflict (commitDraft draft)
    err "write" Conflict (writeDraft draft 0L (bytes "0123"))
    err "truncate" Conflict (truncateDraft draft 0L)
    err "retry again" Conflict (commitDraft draft)
    recovers ()
    same "live file untouched" "abcdefghij" g "f"
    abortDraft draft
    err "aborted read" Closed (readDraft draft 4L 6)
    err "aborted size" Closed (draftSize draft)
    err "aborted commit" Closed (commitDraft draft)
    let doc, draft = conflicted ()
    closeDocument doc
    err "closed document" Revoked (readDraft draft 4L 6)
    let _, draft = conflicted ()
    revoke g
    err "revoked read" Revoked (readDraft draft 4L 6)
    err "revoked size" Revoked (draftSize draft)
    err "revoked commit" Revoked (commitDraft draft))

test "rename keeps the object" (fun () ->
    let g = fresh ()
    put g "old" "object"
    let doc = openRw g "old"
    let draft = stage doc "OBJ"
    ok "rename" (rename g "old" "moved")
    put g "old" "impostor"
    equal "document follows" "object" (docText doc)
    ok "commit follows" (commitDraft draft)
    same "object updated" "OBJect" g "moved"
    same "reused name untouched" "impostor" g "old")

test "moves out of reach" (fun () ->
    let locked = ref false
    let provider =
        createMemProvider ()
        |> withWritePolicy (fun segs -> not (locked.Value && segs.Length > 0 && segs.[0] = "locked"))
    let g = grantOn provider 1L
    ok "mkdir" (mkdir g "sub")
    ok "mkdir" (mkdir g "locked")
    put g "sub/f" "scoped"
    let child = ok "narrow" (narrow g 2L "sub" ReadWrite quota 100)
    let doc = openRw child "f"
    let draft = stage doc "ESCAPE"
    ok "move out of scope" (rename g "sub/f" "outside")
    put g "sub/f" "decoy!"
    refused "read outside scope" (readDocument doc 0L 6)
    refused "commit outside scope" (commitDraft draft)
    same "escaped file" "scoped" g "outside"
    same "decoy" "decoy!" g "sub/f"
    // The policy applies to the current name, not the one that was opened.
    put g "free" "policy"
    let draft = stage (openRw g "free") "DENIED"
    ok "move under policy" (rename g "free" "locked/f")
    locked.Value <- true
    refused "policy at moved alias" (commitDraft draft)
    same "policy kept bytes" "policy" g "locked/f")

test "save targets" (fun () ->
    let g = fresh ()
    put g "f" "secret old contents"
    let t = target g "f" ReplaceExisting
    equal "holder" 1L (saveTargetHolder t)
    let draft = ok "begin" (beginSave t)
    equal "empty base" 0L (ok "size" (draftSize draft))
    equal "no old bytes" "" (draftText draft)
    ok "grow" (truncateDraft draft 4L)
    equal "zeroes, not old bytes" "\000\000\000\000" (draftText draft)
    edit draft 0L "new"
    refused "one save per target" (beginSave t)
    same "staged only" "secret old contents" g "f"
    ok "commit" (commitDraft draft)
    same "replaced whole" "new\000" g "f"
    refused "commit twice" (commitDraft draft)
    refused "target spent" (beginSave t)
    let create = stageSave (target g "race" CreateOnly) "mine"
    put g "race" "theirs"
    err "create race" Conflict (commitDraft create)
    refused "no retry" (commitDraft create)
    same "race winner" "theirs" g "race"
    refused "create over existing" (openSaveTarget g 1L "f" CreateOnly |> bind beginSave |> bind commitDraft)
    same "existing kept" "new\000" g "f"
    refused "replace absent" (openSaveTarget g 1L "absent" ReplaceExisting |> bind beginSave |> bind commitDraft)
    err "absent stays absent" NotFound (read g "absent")
    let closed = target g "closed" CreateOnly
    closeSaveTarget closed
    refused "closed target" (beginSave closed))

test "approved slot substitution" (fun () ->
    let recreateParent g =
        ok "delete parent" (delete g "d")
        ok "new parent" (mkdir g "d")
    let swapParent g =
        ok "away" (rename g "d/f" "x")
        recreateParent g
        ok "back" (rename g "x" "d/f")
    for what, change in
        [ "recreated file", (fun g -> ok "delete" (delete g "d/f"); put g "d/f" "same")
          "renamed away and back", (fun g -> ok "away" (rename g "d/f" "x"); ok "back" (rename g "x" "d/f"))
          "same file, new parent", swapParent ] do
        let g = fresh ()
        ok "mkdir" (mkdir g "d")
        put g "d/f" "same"
        let draft = stageSave (target g "d/f" ReplaceExisting) "bad!"
        change g
        err what Conflict (commitDraft draft)
        same what "same" g "d/f"
    let g = fresh ()
    ok "mkdir" (mkdir g "d")
    let draft = stageSave (target g "d/new" CreateOnly) "bad"
    recreateParent g
    refused "create in substituted parent" (commitDraft draft)
    err "nothing created" NotFound (read g "d/new"))

test "abort, close and invalid ranges" (fun () ->
    let g = fresh ()
    put g "f" "keep"
    let doc = openRw g "f"
    let draft = stage doc "lost"
    refused "negative read" (readDocument doc -1L 1)
    refused "negative length" (readDocument doc 0L -1)
    refused "negative draft read" (readDraft draft -1L 1)
    refused "negative draft length" (readDraft draft 0L -1)
    refused "negative write" (writeDraft draft -1L [| 1uy |])
    refused "write overflow" (writeDraft draft Int64.MaxValue [| 1uy; 2uy |])
    refused "negative truncate" (truncateDraft draft -1L)
    equal "refusals change nothing" "lost" (draftText draft)
    abortDraft draft
    refused "read aborted" (readDraft draft 0L 1)
    refused "commit aborted" (commitDraft draft)
    let t = target g "f" ReplaceExisting
    let save = stageSave t "lost"
    abortDraft save
    refused "commit aborted save" (commitDraft save)
    refused "target spent by abort" (beginSave t)
    same "abort publishes nothing" "keep" g "f"
    closeDocument doc
    refused "read closed" (readDocument doc 0L 1)
    refused "edit closed" (beginDraft doc))

test "read-only and unsupported" (fun () ->
    let g = fresh ()
    put g "f" "data"
    let full = ok "capabilities" (documentCapabilities g "f")
    equal "full" (true, true, true, true, true)
        (full.OpenFile, full.ImportBlob, full.ReadDocument, full.EditDocument, full.ReplaceTarget)
    let ro = ok "narrow" (narrow g 2L "" ReadOnly quota 100)
    let caps = ok "capabilities" (documentCapabilities ro "f")
    equal "read-only" (true, false, false, false)
        (caps.ReadDocument, caps.EditDocument, caps.CreateTarget, caps.ReplaceTarget)
    refused "no write rights" (openDocument ro 2L "f" ReadWrite)
    refused "no replace" (openSaveTarget ro 2L "f" ReplaceExisting)
    refused "no create" (openSaveTarget ro 2L "new" CreateOnly)
    let doc = ok "open" (openDocument ro 2L "f" ReadOnly)
    equal "reads" "data" (docText doc)
    refused "no edit" (beginDraft doc)
    let plain = grantOn (createProvider (memStore ())) 1L
    put plain "f" "data"
    equal "no capabilities" noDocumentCapabilities (ok "capabilities" (documentCapabilities plain "f"))
    err "document" Unsupported (openDocument plain 1L "f" ReadOnly)
    err "live file" Unsupported (openFile plain 1L "f")
    err "import" Unsupported (importBlob plain 1L "f" 100)
    for path, mode in [ "f", ReplaceExisting; "new", CreateOnly ] do
        err "save" Unsupported (openSaveTarget plain 1L path mode |> bind beginSave |> bind commitDraft)
    same "no fallback write" "data" plain "f"
    err "no fallback create" NotFound (read plain "new"))

test "ancestor quotas at commit" (fun () ->
    let scoped byteQuota entries =
        let g = ok "grant" (issueRootGrant (createMemProvider ()) 1L "" ReadWrite byteQuota entries)
        ok "mkdir" (mkdir g "sub")
        g, ok "narrow" (narrow g 2L "sub" ReadWrite byteQuota entries)
    let g, child = scoped 10L 10
    put child "f" "abcd"
    let draft = stage (openRw child "f") "abcdefgh"
    put g "other" "12345"
    err "bytes used since staging" QuotaExceeded (commitDraft draft)
    same "over quota unchanged" "abcd" child "f"
    // Replacing a file gives back its old bytes, so a full grant can still save.
    put g "other" "123456"
    ok "replace at limit" (commitDraft (stageSave (target g "other" ReplaceExisting) "654321"))
    same "replaced at limit" "654321" g "other"
    let g, child = scoped 100L 2
    let draft = stageSave (target child "new" CreateOnly) "x"
    put g "other" ""
    err "entries used since staging" EntryLimitExceeded (commitDraft draft)
    err "no entry" NotFound (read child "new"))

test "live file and imported blob" (fun () ->
    let g = fresh ()
    put g "f" "before"
    let file = ok "open file" (openFile g 3L "f")
    let blob = ok "import" (importBlob g 4L "f" 6)
    equal "holders" (3L, 4L) (openFileHolder file, blobHolder blob)
    refused "import over limit" (importBlob g 4L "f" 5)
    ok "range write" (writeRange g "f" 0L (bytes "AFTER+more")) |> ignore
    equal "live size" 10L (ok "size" (openFileSize file))
    equal "live bytes" "AFTER+more" (text (ok "live" (readOpenFile file 0L 100)))
    (ok "blob copy" (readBlob blob 0L 6)).[0] <- 0uy
    equal "blob size" 6L (ok "size" (blobSize blob))
    equal "blob immutable" "before" (text (ok "blob" (readBlob blob 0L 100)))
    refused "negative file read" (readOpenFile file -1L 1)
    refused "negative blob read" (readBlob blob -1L 1)
    closeOpenFile file
    closeBlob blob
    refused "closed file" (readOpenFile file 0L 1)
    refused "closed blob" (readBlob blob 0L 1))

test "revoke and retire" (fun () ->
    let provider = createMemProvider ()
    let witness = grantOn provider 8L
    put witness "f" "keep"
    /// Everything derived from a child of a new root grant, as calls that must fail later.
    let derive () =
        let root = grantOn provider 1L
        let g = ok "narrow" (narrow root 2L "" ReadWrite quota 100)
        let doc = openRw g "f"
        let delegated = ok "delegate" (delegateDocument doc 9L ReadOnly)
        let draft, save = stage doc "lost", stageSave (target g "new" CreateOnly) "lost"
        let unused = target g "f" ReplaceExisting
        let file = ok "open file" (openFile g 2L "f")
        let drop result = bind (fun _ -> Ok ()) result
        root,
        [ "document", (fun () -> drop (readDocument doc 0L 1))
          "delegate", (fun () -> drop (readDocument delegated 0L 1))
          "new draft", (fun () -> drop (beginDraft doc))
          "draft", (fun () -> commitDraft draft)
          "save", (fun () -> commitDraft save)
          "target", (fun () -> drop (beginSave unused))
          "file", (fun () -> drop (readOpenFile file 0L 1)) ]
    let root, calls = derive ()
    revoke root
    for what, call in calls do err ("revoked " + what) Revoked (call ())
    same "revoked commit" "keep" witness "f"
    err "revoked save" NotFound (read witness "new")
    let _, calls = derive ()
    retire provider
    for what, call in calls do refused ("retired " + what) (call ()))

test "disconnect: host release, then revoke" (fun () ->
    let g = fresh ()
    put g "f" "keep"
    let blob = ok "import" (importBlob g 1L "f" 100)
    let file = ok "open file" (openFile g 1L "f")
    equal "live before release" "keep" (text (ok "live" (readOpenFile file 0L 100)))
    // The host releases deterministically, so a second close must be harmless.
    closeOpenFile file
    closeOpenFile file
    refused "released file" (readOpenFile file 0L 1)
    equal "blob outlives file" "keep" (text (ok "blob" (readBlob blob 0L 100)))
    revoke g
    // Revocation takes precedence over the earlier close.
    err "revoked released file" Revoked (readOpenFile file 0L 1)
    err "revoked blob" Revoked (readBlob blob 0L 1))

let drop result = bind (fun _ -> Ok ()) result
/// A root grant holding d/f and d/sub/g.
let populate g =
    ok "mkdir" (mkdir g "d")
    ok "mkdir" (mkdir g "d/sub")
    put g "d/f" "keep"
    put g "d/sub/g" "deep"
/// Remove that tree and put different contents at the same paths.
let substitute g =
    for path in [ "d/sub/g"; "d/sub"; "d/f"; "d" ] do ok ("delete " + path) (delete g path)
    ok "mkdir" (mkdir g "d")
    ok "mkdir" (mkdir g "d/sub")
    put g "d/f" "evil"
    put g "d/sub/g" "evil"
let approve g holder path = ok ("approve " + path) (narrowFolder g holder path)

test "approved folder" (fun () ->
    let g = ok "grant" (issueRootGrant (createMemProvider ()) 1L "" ReadWrite 50L 9)
    populate g
    let folder = approve g 7L "d"
    equal "holder and rights" (7L, ReadOnly) (grantHolder folder, grantRights folder)
    equal "quotas" (50L, 9) (grantByteQuota folder, grantEntryQuota folder)
    same "reads" "keep" folder "f"
    equal "range" "ee" (text (ok "range" (readRange folder "f" 1L 2)))
    equal "lists" 2 (ok "list" (list folder "")).Length
    equal "not writable" false (canWriteAt folder "f")
    err "write" Denied (write folder "f" (bytes "x"))
    err "mkdir" Denied (mkdir folder "new")
    err "delete" Denied (delete folder "f")
    err "regain write" Denied (narrow folder 8L "" ReadWrite 50L 9)
    err "escape" InvalidPath (read folder "../d/f")
    for path in [ ".."; "../d"; "d/../d"; "/d"; "d/"; "d//sub"; "d\\sub" ] do
        err ("path " + path) InvalidPath (narrowFolder g 7L path)
    err "file" NotDirectory (narrowFolder g 7L "d/f")
    err "missing" NotFound (narrowFolder g 7L "absent")
    same "grant root" "keep" (approve g 7L "") "d/f"
    let nested = ok "nested" (narrow folder 8L "sub" ReadOnly 10L 2)
    same "nested reads" "deep" nested "g"
    revoke folder
    err "revoked" Revoked (read folder "f")
    err "nested revoked" Revoked (read nested "g")
    same "parent kept" "keep" g "d/f")

test "folder policy and missing anchor" (fun () ->
    let g = grantOn (createMemProvider () |> withFolderPolicy (fun segs -> segs.Length > 0 && segs.[0] <> "sealed")) 1L
    populate g
    ok "mkdir" (mkdir g "sealed")
    err "sealed" Denied (narrowFolder g 7L "sealed")
    err "root" Denied (narrowFolder g 7L "")
    same "allowed" "keep" (approve g 7L "d") "f"
    let asked = ref 0
    let once _ =
        asked.Value <- asked.Value + 1
        asked.Value = 1
    let g = grantOn (createMemProvider () |> withFolderPolicy once) 1L
    populate g
    err "policy withdrawn while narrowing" Denied (narrowFolder g 7L "d")
    equal "policy asked twice" 2 asked.Value
    // Without an anchor neither a folder nor a save slot can be pinned.
    let everything : DocumentCapabilities =
        { OpenFile = true
          ImportBlob = true
          ReadDocument = true
          EditDocument = true
          CreateTarget = true
          ReplaceTarget = true }
    let unanchored =
        createProvider (memStore ())
        |> withDocumentHooks { noDocumentHooks with Capabilities = (fun _ -> everything) }
    let g = grantOn unanchored 1L
    populate g
    err "unanchored folder" Unsupported (narrowFolder g 7L "d")
    err "unanchored create" Unsupported (openSaveTarget g 1L "new" CreateOnly)
    err "unanchored replace" Unsupported (openSaveTarget g 1L "d/f" ReplaceExisting)
    equal "unanchored capabilities" { everything with CreateTarget = false; ReplaceTarget = false }
        (ok "capabilities" (documentCapabilities g "d/f"))
    let anchored = grantOn (unanchored |> withDirectoryAnchor (fun _ -> Ok (fun () -> true))) 1L
    equal "anchored capabilities" everything (ok "capabilities" (documentCapabilities anchored "d/f")))

test "approved folder never revives" (fun () ->
    /// Every way to use a folder grant, and grants and handles derived from it.
    let derive g =
        let folder = approve g 7L "d"
        let nested = ok "nested" (narrow folder 8L "sub" ReadOnly quota 100)
        let deeper = ok "deeper" (narrow nested 8L "" ReadOnly quota 100)
        let inner = approve folder 9L "sub"
        let doc = ok "document" (openDocument folder 7L "f" ReadOnly)
        let file = ok "file" (openFile folder 7L "f")
        [ "list", (fun () -> drop (list folder ""))
          "stat", (fun () -> drop (stat folder "f"))
          "read", (fun () -> drop (read folder "f"))
          "range", (fun () -> drop (readRange folder "f" 0L 4))
          "narrow", (fun () -> drop (narrow folder 8L "sub" ReadOnly quota 100))
          "approve", (fun () -> drop (narrowFolder folder 8L "sub"))
          "nested", (fun () -> drop (read nested "g"))
          "deeper", (fun () -> drop (read deeper "g"))
          "inner folder", (fun () -> drop (read inner "g"))
          "document", (fun () -> drop (readDocument doc 0L 4))
          "file", (fun () -> drop (readOpenFile file 0L 4)) ]
    let working calls = for what, call in calls do ok ("working " + what) (call ())
    let dead why calls = for what, call in calls do err (why + " " + what) Revoked (call ())

    let g = fresh ()
    populate g
    let calls = derive g
    working calls
    substitute g
    dead "substituted" calls
    same "parent sees the new folder" "evil" g "d/f"
    // Approving the new folder does not help grants to the old one.
    same "new approval" "evil" (approve g 7L "d") "f"
    dead "still substituted" calls

    let g = fresh ()
    populate g
    let calls = derive g
    revoke g
    dead "parent revoked" calls
    err "approve from revoked" Revoked (narrowFolder g 7L "d")

    let provider = createMemProvider ()
    let g = grantOn provider 1L
    populate g
    let calls = derive g
    retire provider
    dead "retired" calls

    // An anchor that fails once and then recovers must not restore authority.
    let standing = ref true
    let g = grantOn (createMemProvider () |> withDirectoryAnchor (fun _ -> Ok (fun () -> standing.Value))) 1L
    populate g
    let calls = derive g
    standing.Value <- false
    dead "anchor lost" calls
    standing.Value <- true
    dead "anchor back" calls)

test "folder replaced during an operation" (fun () ->
    /// The memory provider behind a store that replaces d just before its n-th call.
    let interposed () =
        let g = fresh ()
        populate g
        let countdown = ref 0
        let join (segs: string[]) = String.Join ("/", segs)
        let at (segs: string[]) =
            countdown.Value <- countdown.Value - 1
            if countdown.Value = 0 then substitute g
            join segs
        let store : BackingStore =
            { Stat = (fun segs -> stat g (at segs))
              List = (fun segs -> list g (at segs))
              ReadFile = (fun segs -> read g (at segs))
              WriteFile = (fun segs data -> write g (at segs) data)
              Delete = (fun segs -> delete g (at segs))
              Mkdir = (fun segs -> mkdir g (at segs)) }
        let provider =
            createProviderWithReadRange store (fun segs offset len -> readRange g (at segs) offset len)
            |> withDirectoryAnchor (fun segs -> captureDirectory g (join segs))
        grantOn provider 1L, countdown
    let calls : (string * int * (Grant -> ScopeResult<unit>)) list =
        [ "list", 1, (fun folder -> drop (list folder ""))
          "stat", 1, (fun folder -> drop (stat folder "f"))
          "read", 1, (fun folder -> drop (read folder "f"))
          "range size", 1, (fun folder -> drop (readRange folder "f" 0L 4))
          "range bytes", 2, (fun folder -> drop (readRange folder "f" 0L 4)) ]
    for what, position, call in calls do
        let outer, countdown = interposed ()
        let folder = approve outer 7L "d"
        ok ("before " + what) (call folder)
        countdown.Value <- position
        err ("during " + what) Revoked (call folder)
        same ("replaced during " + what) "evil" outer "d/f"
    let outer, countdown = interposed ()
    countdown.Value <- 1
    err "during approval" Revoked (narrowFolder outer 7L "d")
    same "replaced during approval" "evil" outer "d/f")

test "folder liveness is asked once" (fun () ->
    let asked = ref 0
    let live () =
        asked.Value <- asked.Value + 1
        true
    let g = grantOn (createMemProvider () |> withLiveness live) 1L
    populate g
    let folder = approve g 7L "d"
    asked.Value <- 0
    equal "live" true (isLive folder)
    equal "one callback" 1 asked.Value)

if failures > 0 then
    eprintfn "FAILED: %d document tests" failures
    exit 1
printfn "PASS: scoped documents (%d checks)" checks

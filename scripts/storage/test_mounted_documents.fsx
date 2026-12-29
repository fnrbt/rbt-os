// Mounted documents end to end: client grant <-> request bytes <-> the volume's one
// owner <-> Jfs2 on a RAM disk. Run: dotnet fsi --exec scripts/storage/test_mounted_documents.fsx
#load "../../lib/storage/BlockClient.fs"
#load "../../lib/storage/VfsScope.fs"
#load "../../lib/storage/Jfs2.fs"
#load "../../services/storage/MountedDocuments.fs"

open System.Text
open VfsScope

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
let jfs what (result: Result<'a, Jfs2.ErrorCode>) : 'a =
    match result with
    | Result.Ok value -> value
    | Result.Error e -> failwithf "%s: unexpected %A" what e

// ---- Volume ----

let ramDisk () : BlockClient.Device =
    let sectors = Array.init 2048 (fun _ -> Array.zeroCreate<byte> 512)
    let transfer (block: int64) (action: byte[] -> unit) : Result<unit, BlockClient.BlockError> =
        if block < 0L || block >= int64 sectors.Length then Result.Error BlockClient.OutOfBounds
        else
            action sectors.[int block]
            Result.Ok ()
    { Capacity = int64 sectors.Length
      BlockSize = 512
      Writable = true
      IsLive = fun () -> true
      Read = fun block data -> transfer block (fun sector -> Array.blit sector 0 data 0 512)
      Write = fun block data -> transfer block (fun sector -> Array.blit data 0 sector 0 512)
      Flush = fun () -> Result.Ok () }

let recovered device =
    match jfs "recover" (Jfs2.recover device Jfs2.anyRoom) with
    | Some volume -> volume
    | None -> failwith "recover: volume is blank"

/// Whole-volume authority, for provisioning, ordinary writes and readback.
let ordinary volume = ok "ordinary grant" (issueRootGrant (Jfs2.provider volume) 1L "" ReadWrite (1L <<< 40) 1000)
let putBytes files path data = ok ("write " + path) (write files path data)
let put files path s = putBytes files path (bytes s)
let same what want files path = equal what want (text (ok what (read files path)))

/// A formatted, closed volume with these root directories and files.
let provision dirs (contents: (string * byte[]) list) =
    let device = ramDisk ()
    jfs "format" (Jfs2.format device)
    let volume = recovered device
    jfs "audit" (Jfs2.audit volume true)
    jfs "activate" (Jfs2.activate volume)
    let files = ordinary volume
    for dir in dirs do ok ("mkdir " + dir) (mkdir files dir)
    for path, data in contents do putBytes files path data
    Jfs2.close volume
    device

let on, off = [| 1uy; 1uy |], [| 1uy; 0uy |]

type Rig =
    { Device: BlockClient.Device
      Volume: Jfs2.Volume
      Files: Grant
      Owner: int -> int -> (unit -> bool) -> byte[] -> byte[] }

let start device =
    let volume = recovered device
    equal "root audit" true (MountedDocuments.auditRoot volume)
    jfs "activate" (Jfs2.activate volume)
    { Device = device; Volume = volume; Files = ordinary volume; Owner = MountedDocuments.owner volume }

let fresh () =
    provision
        [ "Documents"; "Documents/sub"; "inner-Documents" ]
        [ "powerbox-tree", on
          "grants", on
          "powerbox", on
          "inner-powerbox", on
          "Documents/a.txt", bytes "outer!"
          "Documents/sub/b.txt", bytes "nested"
          "inner-Documents/a.txt", bytes "inner!" ]
    |> start

// ---- Clients ----

/// One process on one lane. Only the transport's view of it can be altered.
type Client(rig: Rig, lane: int, serial: int) =
    member val Serial = serial with get, set
    member val Alive = true with get, set
    /// Asked after the owner has replied: lose this reply?
    member val LoseReply : (unit -> bool) = (fun () -> false) with get, set
    member val Requests = ResizeArray<byte[]>()
    member client.Deliver (request: byte[]) : byte[] =
        rig.Owner lane client.Serial (fun () -> client.Alive) (Array.copy request)
    /// An empty reply is no reply, as in the message transport.
    member client.Send (request: byte[]) : byte[] option =
        client.Requests.Add (Array.copy request)
        let reply = client.Deliver request
        if client.LoseReply () || reply.Length = 0 then None else Some (Array.copy reply)

let tryConnect (client: Client) prefix = MountedDocuments.connect client.Send prefix
let connect (client: Client) prefix =
    match tryConnect client prefix with
    | Some grant -> grant
    | None -> failwithf "connect %A: refused" prefix
let noGrant what (client: Client) prefix = equal what true (tryConnect client prefix).IsNone
let outer rig = connect (Client(rig, 1, 101)) ""

let openRw g path = ok ("open " + path) (openDocument g 1L path ReadWrite)
let docText doc = text (ok "read document" (readDocument doc 0L 100))
let readA g = openDocument g 1L "a.txt" ReadOnly |> bind (fun doc -> readDocument doc 0L 100)
let seesA what want g = equal what want (text (ok what (readA g)))
let edit draft offset s = ok "write draft" (writeDraft draft offset (bytes s))
let stage doc s =
    let draft = ok "begin draft" (beginDraft doc)
    edit draft 0L s
    draft
let target g path mode = ok ("target " + path) (openSaveTarget g 1L path mode)
let stageSave target s =
    let draft = ok "begin save" (beginSave target)
    edit draft 0L s
    draft
let names g path = ok "list" (list g path) |> Array.map (fun (e: DirEntry) -> e.Name) |> Array.sort

// ---- Documents ----

test "pinned read and edit" (fun () ->
    let rig = fresh ()
    let g = outer rig
    let doc = openRw g "a.txt"
    let frozen = ok "delegate" (delegateDocument doc 2L ReadOnly)
    equal "read" "outer!" (docText doc)
    equal "window" "te" (text (ok "window" (readDocument doc 2L 2)))
    let draft = stage doc "EDIT"
    same "staged only" "outer!" rig.Files "Documents/a.txt"
    refused "delegate cannot edit" (beginDraft frozen)
    ok "commit" (commitDraft draft)
    same "published" "EDITr!" rig.Files "Documents/a.txt"
    refused "commit twice" (commitDraft draft)
    equal "document advances" "EDITr!" (docText doc)
    err "delegate stays pinned" Changed (readDocument frozen 0L 6)
    ok "second edit" (commitDraft (stage doc "again!"))
    same "second edit published" "again!" rig.Files "Documents/a.txt"
    same "inner file untouched" "inner!" rig.Files "inner-Documents/a.txt")

test "equal-length ordinary writes" (fun () ->
    let rig = fresh ()
    let g = outer rig
    for what, change in
        [ "whole write", (fun () -> put rig.Files "Documents/a.txt" "OTHER!")
          "same bytes", (fun () -> put rig.Files "Documents/a.txt" "OTHER!")
          "range write", (fun () -> ok "range" (writeRange rig.Files "Documents/a.txt" 0L (bytes "other")) |> ignore) ] do
        let doc = openRw g "a.txt"
        let draft = stage doc "mine!!"
        change ()
        let now = text (ok "read" (read rig.Files "Documents/a.txt"))
        err (what + ": read") Changed (readDocument doc 0L 6)
        err (what + ": commit") Conflict (commitDraft draft)
        same (what + ": kept") now rig.Files "Documents/a.txt")

test "sparse patch" (fun () ->
    let rig = fresh ()
    let original = Array.init 3000 (fun i -> byte (i * 31 + (i >>> 8)))
    putBytes rig.Files "Documents/a.txt" original
    let doc = openRw (outer rig) "a.txt"
    let draft = ok "begin" (beginDraft doc)
    edit draft 10L "AA"
    edit draft 1500L "BB"
    ok "shrink" (truncateDraft draft 2500L)
    edit draft 100000L "end"
    ok "grow" (truncateDraft draft 100010L)
    ok "commit" (commitDraft draft)
    let want = Array.zeroCreate<byte> 100010
    Array.blit original 0 want 0 2500
    for at, s in [ 10, "AA"; 1500, "BB"; 100000, "end" ] do Array.blit (bytes s) 0 want at s.Length
    equal "patched file" true (ok "read" (read rig.Files "Documents/a.txt") = want)
    equal "far window" "\000end\000" (text (ok "far" (readDocument doc 99999L 5))))

test "save" (fun () ->
    let rig = fresh ()
    let g = outer rig
    let created = stageSave (target g "new.txt" CreateOnly) "created"
    err "not created yet" NotFound (stat rig.Files "Documents/new.txt")
    ok "create" (commitDraft created)
    refused "target is spent" (commitDraft created)
    ok "replace" (commitDraft (stageSave (target g "a.txt" ReplaceExisting) "new"))
    refused "create over existing"
        (openSaveTarget g 1L "a.txt" CreateOnly |> bind beginSave |> bind commitDraft)
    let aborted = stageSave (target g "aborted.txt" CreateOnly) "lost"
    abortDraft aborted
    refused "commit aborted" (commitDraft aborted)
    let closed = target g "closed.txt" CreateOnly
    closeSaveTarget closed
    refused "closed target" (beginSave closed)
    // Publications are durable; the authority of the old mount is not.
    Jfs2.close rig.Volume
    let again = start rig.Device
    same "created file" "created" again.Files "Documents/new.txt"
    same "replaced whole" "new" again.Files "Documents/a.txt"
    equal "nothing else created" [| "a.txt"; "new.txt"; "sub" |] (names (outer again) "")
    refused "old mount" (readA g))

test "create race" (fun () ->
    let rig = fresh ()
    let draft = stageSave (target (outer rig) "race.txt" CreateOnly) "mine"
    put rig.Files "Documents/race.txt" "theirs"
    err "surprise create" Conflict (commitDraft draft)
    refused "no retry" (commitDraft draft)
    same "winner kept" "theirs" rig.Files "Documents/race.txt")

test "replacement slot" (fun () ->
    let path = "Documents/a.txt"
    let rewrite files = put files path "outer!"
    let recreate files =
        ok "delete" (delete files path)
        rewrite files
    let awayAndBack files =
        ok "away" (rename files path "Documents/away.txt")
        ok "back" (rename files "Documents/away.txt" path)
    for what, change in
        [ "new revision", rewrite
          "recreated", recreate
          "renamed away and back", awayAndBack ] do
        let rig = fresh ()
        let draft = stageSave (target (outer rig) "a.txt" ReplaceExisting) "bad"
        change rig.Files
        err what Conflict (commitDraft draft)
        same what "outer!" rig.Files path)

test "renames" (fun () ->
    let rig = fresh ()
    let g = outer rig
    let doc = openRw g "a.txt"
    let draft = stage doc "MOVED"
    ok "move within scope" (rename rig.Files "Documents/a.txt" "Documents/sub/c.txt")
    put rig.Files "Documents/a.txt" "decoy!"
    equal "document follows" "outer!" (docText doc)
    ok "commit follows" (commitDraft draft)
    same "moved file updated" "MOVED!" rig.Files "Documents/sub/c.txt"
    let draft = stage doc "ESCAPE"
    ok "move out of scope" (rename rig.Files "Documents/sub/c.txt" "outside.txt")
    refused "read outside scope" (readDocument doc 0L 6)
    refused "commit outside scope" (commitDraft draft)
    same "outside file untouched" "MOVED!" rig.Files "outside.txt"
    same "decoy untouched" "decoy!" rig.Files "Documents/a.txt")

test "open file and import" (fun () ->
    let rig = fresh ()
    let g = outer rig
    let file = ok "open file" (openFile g 1L "a.txt")
    let blob = ok "import" (importBlob g 1L "a.txt" 6)
    refused "import over limit" (importBlob g 1L "a.txt" 5)
    put rig.Files "Documents/a.txt" "ordinary edit"
    equal "live file follows" "ordinary edit" (text (ok "live" (readOpenFile file 0L 100)))
    equal "blob is fixed" "outer!" (text (ok "blob" (readBlob blob 0L 100)))
    closeOpenFile file
    closeBlob blob
    refused "closed file" (readOpenFile file 0L 1)
    refused "closed blob" (readBlob blob 0L 1))

// ---- Authority ----

test "confinement" (fun () ->
    let rig = fresh ()
    let g = outer rig
    equal "outer names" [| "a.txt"; "sub" |] (names g "")
    equal "inner names" [| "a.txt" |] (names (connect (Client(rig, 2, 102)) "inner-") "")
    for path in [ "grants"; "powerbox"; "../grants"; "/grants"; "sub/../../grants"; "../inner-Documents/a.txt" ] do
        refused ("document " + path) (openDocument g 1L path ReadOnly)
        refused ("file " + path) (openFile g 1L path)
        refused ("import " + path) (importBlob g 1L path 100)
    refused "save outside" (openSaveTarget g 1L "../new" CreateOnly |> bind beginSave |> bind commitDraft)
    err "nothing outside" NotFound (stat rig.Files "new")
    for prefix in [ "inner"; "Inner-"; "other-"; "../"; "/" ] do
        noGrant ("prefix " + prefix) (Client(rig, 3, 103)) prefix)

test "folder grant and local revocation" (fun () ->
    let rig = fresh ()
    let g, other = outer rig, connect (Client(rig, 2, 102)) ""
    let folder () = ok "folder" (narrow g 2L "sub" ReadOnly (grantByteQuota g) (grantEntryQuota g))
    let first, second = folder (), folder ()
    equal "folder names" [| "b.txt" |] (names first "")
    equal "folder document" "nested" (docText (ok "open" (openDocument first 2L "b.txt" ReadOnly)))
    refused "folder is read-only" (openDocument first 2L "b.txt" ReadWrite)
    refused "folder is confined" (openDocument first 2L "../a.txt" ReadOnly)
    revoke first
    refused "revoked folder" (list first "")
    let doc = openRw g "a.txt"
    let frozen = ok "delegate" (delegateDocument doc 2L ReadOnly)
    let draft, save = stage doc "lost!!", stageSave (target g "lost.txt" CreateOnly) "lost"
    let file = ok "open file" (openFile g 1L "a.txt")
    revoke g
    refused "sibling folder" (list second "")
    refused "document" (readDocument doc 0L 1)
    refused "delegate" (readDocument frozen 0L 1)
    refused "file" (readOpenFile file 0L 1)
    refused "draft" (commitDraft draft)
    refused "save" (commitDraft save)
    same "draft not published" "outer!" rig.Files "Documents/a.txt"
    err "save not published" NotFound (stat rig.Files "Documents/lost.txt")
    seesA "other connection lives" "outer!" other)

test "tokens" (fun () ->
    let rig = fresh ()
    // Files inside the tree confer nothing, whatever they are called.
    for name in [ "grants"; "powerbox"; "inner-powerbox" ] do putBytes rig.Files ("Documents/" + name) on
    for token in [ "grants"; "powerbox" ] do
        for bad in [ [||]; [| 1uy |]; [| 1uy; 1uy; 1uy |]; off; [| 0uy; 1uy |]; [| 2uy; 1uy |] ] do
            putBytes rig.Files token bad
            noGrant (sprintf "%s = %A" token bad) (Client(rig, 1, 101)) ""
        ok "delete" (delete rig.Files token)
        noGrant (token + " absent") (Client(rig, 1, 101)) ""
        putBytes rig.Files token on
        seesA (token + " restored") "outer!" (outer rig))

test "token revocation and ABA" (fun () ->
    for token in [ "grants"; "powerbox" ] do
        for what, withdraw in
            [ "revoked", (fun files -> putBytes files token off)
              "deleted", (fun files -> ok "delete" (delete files token)) ] do
            let rig = fresh ()
            let g = outer rig
            let doc = openRw g "a.txt"
            let first, second = stage doc "lost!!", stage doc "lost!!"
            let label = token + " " + what
            withdraw rig.Files
            refused (label + ": commit") (commitDraft first)
            refused (label + ": open") (readA g)
            putBytes rig.Files token on
            refused (label + ", replaced: read") (readDocument doc 0L 1)
            refused (label + ", replaced: commit") (commitDraft second)
            refused (label + ", replaced: open") (readA g)
            same label "outer!" rig.Files "Documents/a.txt"
            seesA (label + ", replaced: new connection") "outer!" (outer rig)
    // Unobserved in between: the old grant must still notice the replacement.
    let rig = fresh ()
    let g = outer rig
    let inner = connect (Client(rig, 2, 102)) "inner-"
    putBytes rig.Files "powerbox" off
    putBytes rig.Files "powerbox" on
    refused "unobserved ABA" (readA g)
    seesA "inner token is separate" "inner!" inner)

// ---- Lanes and senders ----

test "independent connections" (fun () ->
    let left, right = fresh (), fresh ()
    // Same lane, serial and paths on two volumes, interleaved.
    let docs = [ for rig in [ left; right ] -> openRw (outer rig) "a.txt" ]
    let drafts = List.map2 stage docs [ "left!!"; "right!" ]
    for draft in drafts do ok "commit" (commitDraft draft)
    same "left volume" "left!!" left.Files "Documents/a.txt"
    same "right volume" "right!" right.Files "Documents/a.txt"
    // Every lane of one volume, each with the same path and process.
    let grants = [ for lane in 1 .. 18 -> connect (Client(left, lane, 500)) "" ]
    let docs = [ for g in grants -> openRw g "a.txt" ]
    for doc in docs do equal "lane reads" "left!!" (docText doc)
    let first, second = stage docs.[0] "first!", stage docs.[17] "second"
    ok "first lane wins" (commitDraft first)
    err "last lane conflicts" Conflict (commitDraft second)
    revoke grants.[0]
    seesA "last lane lives" "first!" grants.[17])

test "lane replacement and replay" (fun () ->
    let rig = fresh ()
    let a = Client(rig, 3, 301)
    let old = connect a ""
    let stale = stage (openRw old "a.txt") "stale!"
    let current = connect a ""
    refused "stale generation: commit" (commitDraft stale)
    refused "stale generation: open" (readA old)
    // Record a whole successful edit, then hand the lane to another process.
    let from = a.Requests.Count
    let doc = openRw current "a.txt"
    ok "commit" (commitDraft (stage doc "mine!!"))
    let recorded = a.Requests.GetRange(from, a.Requests.Count - from)
    let pending = stage doc "late!!"
    put rig.Files "Documents/a.txt" "other!"
    let unread = openRw current "sub/b.txt"
    let lost = stage unread "LATE!!"
    a.Alive <- false
    let b = Client(rig, 3, 302)
    let replacement = connect b ""
    // Alive again, so that only the lane's new binding can refuse it.
    a.Alive <- true
    refused "replaced sender: read" (readDocument unread 0L 1)
    refused "replaced sender: commit" (commitDraft lost)
    refused "replaced sender: earlier draft" (commitDraft pending)
    for request in recorded do
        b.Deliver request |> ignore
        a.Deliver request |> ignore
    same "replay changes nothing" "other!" rig.Files "Documents/a.txt"
    same "nested file unchanged" "nested" rig.Files "Documents/sub/b.txt"
    seesA "replacement lives" "other!" replacement)

test "sender identity" (fun () ->
    for what, change in
        [ "wrong serial", (fun (client: Client) -> client.Serial <- 999)
          "dead sender", (fun (client: Client) -> client.Alive <- false) ] do
        let rig = fresh ()
        let client = Client(rig, 4, 401)
        let g = connect client ""
        let doc = openRw g "a.txt"
        let draft = stage doc "forged"
        let save = stageSave (target g "forged.txt" CreateOnly) "forged"
        change client
        refused (what + ": read") (readDocument doc 0L 1)
        refused (what + ": commit") (commitDraft draft)
        refused (what + ": save") (commitDraft save)
        same what "outer!" rig.Files "Documents/a.txt"
        err (what + ": not created") NotFound (stat rig.Files "Documents/forged.txt")
    let dead = Client(fresh (), 4, 401)
    dead.Alive <- false
    noGrant "dead sender cannot connect" dead "")

// ---- Document-only lanes ----
//
// Lanes 19 to 21. The first successful connect binds the lane to one scope for as
// long as the volume is mounted: a launcher binds it, later workers take it over.

test "delegated lane keeps its prefix" (fun () ->
    let rig = fresh ()
    for lane in 19 .. 21 do
        for prefix, other, want in [ "", "inner-", "outer!"; "inner-", "", "inner!" ] do
            let rig = fresh ()
            let label = sprintf "lane %d, prefix %A" lane prefix
            let launcher = Client(rig, lane, 601)
            revoke (connect launcher prefix)
            launcher.Alive <- false
            let worker = Client(rig, lane, 602)
            // The first thing a worker asks for may already be the wrong scope.
            noGrant (label + ": switch") worker other
            let g = connect worker prefix
            seesA label want g
            refused (label + ": path to the other tree") (openDocument g 1L ("../" + other + "Documents/a.txt") ReadOnly)
            noGrant (label + ": switch while connected") worker other
            seesA (label + ": same scope again") want (connect worker prefix)
            // The refused scope is itself in order.
            connect (Client(rig, 18, 603)) other |> ignore
    // Ordinary lanes are not bound.
    let client = Client(rig, 18, 604)
    seesA "ordinary lane" "outer!" (connect client "")
    seesA "ordinary lane switches" "inner!" (connect client "inner-"))

test "delegated lane: failed connects bind nothing" (fun () ->
    let rig = fresh ()
    let client = Client(rig, 19, 601)
    noGrant "unprovisioned" client "other-"
    client.Alive <- false
    noGrant "dead sender" client ""
    client.Alive <- true
    putBytes rig.Files "powerbox" off
    noGrant "withdrawn" client ""
    putBytes rig.Files "powerbox" on
    seesA "lane was still free" "inner!" (connect client "inner-")
    noGrant "now it is bound" client "")

test "delegated lane: reconnect retires the old generation" (fun () ->
    let rig = fresh ()
    let launcher, worker = Client(rig, 19, 601), Client(rig, 19, 602)
    let hold client =
        let g = connect client ""
        g, stage (openRw g "a.txt") "stale!"
    // All senders stay alive, so only the lane's current binding can refuse them.
    let retired what (g, draft) =
        refused (what + ": open") (readA g)
        refused (what + ": commit") (commitDraft draft)
    let first = hold launcher
    let second = hold worker
    retired "old sender" first
    let current = connect worker ""
    retired "old generation" second
    same "nothing published" "outer!" rig.Files "Documents/a.txt"
    ok "current commit" (commitDraft (stage (openRw current "a.txt") "fresh!"))
    same "current published" "fresh!" rig.Files "Documents/a.txt")

test "delegated lane: scope ABA" (fun () ->
    let rewrite token (rig: Rig) = putBytes rig.Files token on
    let recreate token (rig: Rig) =
        ok "delete" (delete rig.Files token)
        rewrite token rig
    let moveDocuments (rig: Rig) =
        let move a b = jfs "move" (Jfs2.rename rig.Volume Jfs2.RootId Jfs2.RootId (bytes a) (bytes b) false)
        move "Documents" "away"
        move "away" "Documents"
    // The marker is immutable in a mounted volume, so nothing is promised about
    // new bindings once it has been replaced behind the owner's back.
    for what, rebinds, change in
        [ "grants rewritten", true, rewrite "grants"
          "grants recreated", true, recreate "grants"
          "powerbox rewritten", true, rewrite "powerbox"
          "powerbox recreated", true, recreate "powerbox"
          "Documents moved away and back", true, moveDocuments
          "marker rewritten", false, rewrite "powerbox-tree" ] do
        let rig, other = fresh (), fresh ()
        let launcher = Client(rig, 19, 601)
        let old = connect launcher ""
        // Same lane and process on another mount, bound to another prefix.
        let elsewhere = Client(other, 19, 601)
        let untouched = connect elsewhere "inner-"
        change rig
        refused (what + ": old grant") (readA old)
        noGrant (what + ": launcher") launcher ""
        noGrant (what + ": worker") (Client(rig, 19, 602)) ""
        if rebinds then
            seesA (what + ": new lane") "outer!" (connect (Client(rig, 20, 603)) "")
            noGrant (what + ": still stale") (Client(rig, 19, 604)) ""
            noGrant (what + ": no other prefix") (Client(rig, 19, 604)) "inner-"
        seesA (what + ": other mount") "inner!" untouched
        seesA (what + ": other mount reconnects") "inner!" (connect elsewhere "inner-"))

test "delegated lane: binding ends with the mount" (fun () ->
    let rig = fresh ()
    let old = connect (Client(rig, 19, 601)) ""
    Jfs2.close rig.Volume
    let again = start rig.Device
    seesA "bound anew" "inner!" (connect (Client(again, 19, 601)) "inner-")
    refused "old mount" (readA old))

// ---- Lost replies ----

/// Commit, losing exactly the first reply after which `path` holds something else.
/// The transport works again afterwards, so a retry would get through.
let commitLosingReply (rig: Rig) (client: Client) path draft =
    let contents () =
        match read rig.Files path with
        | Ok data -> Some data
        | Err NotFound -> None
        | Err e -> failwithf "probe %s: %A" path e
    let before = contents ()
    let lost : int option ref = ref None
    client.LoseReply <- fun () ->
        if lost.Value.IsNone && contents () <> before then
            lost.Value <- Some (client.Requests.Count - 1)
            true
        else false
    let result = commitDraft draft
    match lost.Value with
    | None -> failwithf "no reply was lost after publication: %A" result
    | Some index ->
        err "lost reply" Uncertain result
        client.Requests.[index]

test "lost reply to an edit" (fun () ->
    let rig = fresh ()
    let client = Client(rig, 5, 501)
    let draft = stage (openRw (connect client "") "a.txt") "mine!!"
    let request = commitLosingReply rig client "Documents/a.txt" draft
    same "edit was published" "mine!!" rig.Files "Documents/a.txt"
    put rig.Files "Documents/a.txt" "after!"
    refused "no retry" (commitDraft draft)
    refused "draft is spent" (writeDraft draft 0L (bytes "x"))
    client.Deliver request |> ignore
    same "published once" "after!" rig.Files "Documents/a.txt")

test "lost reply to a save" (fun () ->
    let rig = fresh ()
    let client = Client(rig, 5, 501)
    let destination = target (connect client "") "new.txt" CreateOnly
    let draft = stageSave destination "mine"
    commitLosingReply rig client "Documents/new.txt" draft |> ignore
    same "save was published" "mine" rig.Files "Documents/new.txt"
    ok "delete" (delete rig.Files "Documents/new.txt")
    refused "no retry" (commitDraft draft)
    refused "target is spent" (beginSave destination)
    err "published once" NotFound (stat rig.Files "Documents/new.txt"))

// ---- Root audit ----

test "root audit" (fun () ->
    let audited dirs files =
        let volume = recovered (provision dirs files)
        let result = MountedDocuments.auditRoot volume
        Jfs2.close volume
        result
    let marker = [ "powerbox-tree", on ]
    let trees = [ "Documents"; "inner-Documents"; "inner-inner-Documents" ]
    equal "marked trees" true (audited (trees @ [ "Documents/any" ]) marker)
    equal "files only" true (audited [] [ "grants", on ])
    for tree in trees do equal ("unmarked " + tree) false (audited [ tree ] [ "grants", on ])
    for bad in [ [||]; [| 1uy |]; off; [| 1uy; 1uy; 1uy |] ] do
        equal (sprintf "marker %A" bad) false (audited [ "Documents" ] [ "powerbox-tree", bad ])
    equal "marker is a directory" false (audited [ "powerbox-tree"; "Documents" ] [])
    for wrong in [ "Other"; "documents"; "other-Documents"; "inner-inner-inner-Documents" ] do
        equal ("directory " + wrong) false (audited [ "Documents"; wrong ] marker))

if failures > 0 then
    eprintfn "FAILED: %d mounted document tests" failures
    exit 1
printfn "PASS: mounted documents (%d checks)" checks

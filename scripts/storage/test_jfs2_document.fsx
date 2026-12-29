// Documents, drafts, save targets and live files of VfsScope over real JFS2
// volumes, each on a small in-memory device with a volatile write cache.
// Run: dotnet fsi --exec scripts/storage/test_jfs2_document.fsx
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/Jfs2.fs"

open System
open System.Text

// VfsScope stays qualified: VfsScope.Ok would shadow the Result.Ok of volumes.
let ok what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: unexpected %A" what e

let expect what want (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Err e when e = want -> ()
    | VfsScope.Err e -> failwithf "%s: expected %A, got %A" what want e
    | VfsScope.Ok _ -> failwithf "%s: expected %A, got success" what want

/// For refusals whose exact reason is not part of the contract.
let refused what (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Err _ -> ()
    | VfsScope.Ok _ -> failwithf "%s: expected a refusal, got success" what

let thenDo (next: 'a -> VfsScope.ScopeResult<'b>) (result: VfsScope.ScopeResult<'a>) : VfsScope.ScopeResult<'b> =
    match result with
    | VfsScope.Ok value -> next value
    | VfsScope.Err e -> VfsScope.Err e

let done' what (result: Result<'a, Jfs2.ErrorCode>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: unexpected %A" what e

let same what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    same (what + " length") expected.Length actual.Length
    let mutable i = 0
    while i < expected.Length && expected.[i] = actual.[i] do i <- i + 1
    if i < expected.Length then failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]

let ascii (s: string) = Encoding.ASCII.GetBytes s
let zeros n = Array.zeroCreate<byte> n
/// Never zero, so a hole cannot pass for data.
let pattern n salt = Array.init n (fun i -> byte (1 + (i * 31 + i / 256 * 7 + salt * 17) % 255))
/// `data` written over `bytes` at `offset`, within its length.
let patched (bytes: byte[]) offset (data: byte[]) =
    let result = Array.copy bytes
    Array.blit data 0 result offset data.Length
    result

// ---- Device: a volatile write cache in front of durable blocks ----

type Disk(image: byte[], blockSize: int) =
    let latest = Array.copy image
    let durable = Array.copy image
    // The blocks in which the two may differ: `pending` lists those marked dirty.
    let dirty = Array.zeroCreate<bool> (image.Length / blockSize)
    let pending = Array.zeroCreate<int> dirty.Length
    let mutable pendingCount = 0
    let mutable newest = -1
    let mutable cut = false
    let mutable flushed = false
    let bounds (block: int64) (data: byte[]) =
        if data.Length <> blockSize || block < 0L || block >= int64 (image.Length / blockSize) then
            failwithf "malformed transfer of %d bytes at block %d" data.Length block
        int block * blockSize
    member val Writes = 0 with get, set
    member val Flushes = 0 with get, set
    /// Power is lost right after this many writes.
    member val PowerAfter = Int32.MaxValue with get, set
    /// The flush with this number fails and orders nothing.
    member val FailFlush = 0 with get, set
    /// Called with the number of each flush before it takes effect.
    member val OnFlush : int -> unit = ignore with get, set
    /// Called once, at the end of the first read of block 0 after a successful flush.
    member val OnHeaderRead : unit -> unit = ignore with get, set
    /// Whether an operation was attempted after the power loss.
    member _.Cut = cut
    member _.BlockSize = blockSize
    member _.Latest = latest
    member _.Flushed = durable
    /// Flushed writes plus only the most recent unflushed one.
    member _.FlushedAndNewest =
        let result = Array.copy durable
        if newest >= 0 then Array.blit latest newest result newest blockSize
        result
    member disk.Arm powerAfter =
        disk.Writes <- 0
        disk.Flushes <- 0
        disk.PowerAfter <- powerAfter
        flushed <- false
    member disk.Device : BlockClient.Device =
        let dead () =
            if disk.Writes >= disk.PowerAfter then cut <- true
            cut
        { Capacity = int64 (image.Length / blockSize)
          BlockSize = blockSize
          Writable = true
          IsLive = fun () -> true
          Read = fun block data ->
            Array.blit latest (bounds block data) data 0 blockSize
            if block = 0L && flushed then
                let action = disk.OnHeaderRead
                disk.OnHeaderRead <- ignore
                action ()
            Ok ()
          Write = fun block data ->
            let at = bounds block data
            if dead () then Error BlockClient.IoError
            else
                Array.blit data 0 latest at blockSize
                newest <- at
                let index = int block
                if not dirty.[index] then
                    dirty.[index] <- true
                    pending.[pendingCount] <- index
                    pendingCount <- pendingCount + 1
                disk.Writes <- disk.Writes + 1
                Ok ()
          Flush = fun () ->
            disk.Flushes <- disk.Flushes + 1
            (disk.OnFlush) disk.Flushes
            if dead () || disk.Flushes = disk.FailFlush then Error BlockClient.IoError
            else
                for i in 0 .. pendingCount - 1 do
                    let index = pending.[i]
                    Array.blit latest (index * blockSize) durable (index * blockSize) blockSize
                    dirty.[index] <- false
                pendingCount <- 0
                newest <- -1
                flushed <- true
                Ok () }

// ---- Volumes: at most 1024 sectors, whose redo log holds 96 of them ----

/// No operation here may ask to retain anything near the size of a sparse file.
let room bytes = bytes <= 16L * 1024L * 1024L

/// Recover, prove ownership, then activate.
let mount (disk: Disk) =
    match done' "recover" (Jfs2.recover disk.Device room) with
    | None -> failwith "recover: volume is blank"
    | Some v ->
        done' "audit" (Jfs2.audit v true)
        done' "activate" (Jfs2.activate v)
        v

let idOf v (path: string) =
    path.Split('/')
    |> Array.fold (fun dir name -> done' ("lookup " + path) (Jfs2.lookup v dir (ascii name))) Jfs2.RootId

let parentOf v (path: string) =
    let slash = path.LastIndexOf('/')
    if slash < 0 then Jfs2.RootId, path else idOf v (path.Substring(0, slash)), path.Substring(slash + 1)

let create v path kind =
    let dir, name = parentOf v path
    done' ("create " + path) (Jfs2.create v dir (ascii name) kind)
let mkdir v path = create v path Jfs2.DirectoryKind |> ignore
let put v path (data: byte[]) =
    let dir, name = parentOf v path
    done' ("replace " + path) (Jfs2.replace v dir (ascii name) (int64 data.Length) (Jfs2.ofArray data))
let remove v path kind =
    let dir, name = parentOf v path
    done' ("remove " + path) (Jfs2.remove v dir (ascii name) kind)
let move v source target replacing =
    let src, oldName = parentOf v source
    let dst, newName = parentOf v target
    done' ("move " + source) (Jfs2.rename v src dst (ascii oldName) (ascii newName) replacing)
let exists v path =
    let dir, name = parentOf v path
    match Jfs2.lookup v dir (ascii name) with
    | Ok _ -> true
    | Error Jfs2.NotFound -> false
    | Error e -> failwithf "lookup %s: unexpected %A" path e

/// The buffer starts dirty, so an unfilled hole shows.
let readAt v id offset count =
    let bytes = Array.create count 0xAAuy
    let n = done' "volume read" (Jfs2.read v id offset (int64 count) (Jfs2.toArray bytes))
    Array.sub bytes 0 (int n)
let contents v path =
    let id = idOf v path
    readAt v id 0L (int (done' "stat" (Jfs2.stat v id)).Size)

let tagKey, tagValue = ascii "user.tag", ascii "keep me"
let tag v id = done' "set tag" (Jfs2.setAttribute v id tagKey tagValue)
let checkIdentity what v path id =
    same (what + ": id") id (idOf v path)
    sameBytes (what + ": attribute") tagValue (done' "get tag" (Jfs2.getAttribute v id tagKey))

/// Two independent providers on one volume with directories "work" and "outside".
type World = { Disk: Disk; Volume: Jfs2.Volume; A: VfsScope.Provider; B: VfsScope.Provider }

let openWorld disk =
    let v = mount disk
    { Disk = disk; Volume = v; A = Jfs2.provider v; B = Jfs2.provider v }

let worldOf sectors blockSize =
    let disk = Disk(zeros (sectors * 512), blockSize)
    done' "format" (Jfs2.format disk.Device)
    let w = openWorld disk
    mkdir w.Volume "work"
    mkdir w.Volume "outside"
    w
let world blockSize = worldOf 1024 blockSize
/// About a hundred objects, so that `reuseId` comes round quickly.
let smallWorld () = worldOf 300 512

/// The action may not change a single byte of the medium.
let untouched what (disk: Disk) (action: unit -> unit) =
    let before = Array.copy disk.Latest
    action ()
    sameBytes (what + ": medium") before disk.Latest

/// The index leaf holding a name: directory keys are the low 20 bits of the name's
/// CRC32, and a leaf covers 32 adjacent keys.
let leafOf (name: string) =
    let mutable crc = 0xFFFFFFFFu
    for b in ascii name do
        crc <- crc ^^^ uint32 b
        for _ in 1 .. 8 do
            crc <- (crc >>> 1) ^^^ (if (crc &&& 1u) = 0u then 0u else 0xEDB88320u)
    (~~~crc &&& 0xFFFFFu) / 32u

/// Give `path` a lasting sibling in the same index leaf. Until that is removed,
/// linking or unlinking `path` neither allocates nor frees an index block.
let pinLeaf v (path: string) =
    let slash = path.LastIndexOf('/')
    let leaf = leafOf (path.Substring(slash + 1))
    let sibling = Seq.initInfinite (fun i -> $"pin{i}") |> Seq.find (fun name -> leafOf name = leaf)
    create v (path.Substring(0, slash + 1) + sibling) Jfs2.FileKind |> ignore

/// Run `release`, which frees object `wanted`, then recreate `path` until it gets
/// that very id. With its leaf pinned, each attempt takes exactly one object, the
/// next free one, and removing it restores the free set. The attempts thus visit
/// every free id once before any repeats, and `wanted` must be among them.
let reuseId v wanted path kind (release: unit -> unit) =
    pinLeaf v path
    release ()
    let visited = System.Collections.Generic.HashSet<int64>()
    let mutable id = create v path kind
    while id <> wanted do
        if not (visited.Add id) then
            failwithf "%s: id %d is not among the %d free ones" path wanted visited.Count
        remove v path kind
        id <- create v path kind
    same ("reused id of " + path) wanted (idOf v path)

// ---- Handles ----

let rw, ro = VfsScope.ReadWrite, VfsScope.ReadOnly

let grantOn provider holder subdir rights =
    VfsScope.issueRootGrant provider holder subdir rights Int64.MaxValue Int32.MaxValue |> ok "grant"
let openDoc grant path rights =
    VfsScope.openDocument grant (VfsScope.grantHolder grant) path rights |> ok ("open document " + path)
let openLive grant path = VfsScope.openFile grant (VfsScope.grantHolder grant) path |> ok ("open file " + path)
let openTarget grant path mode = VfsScope.openSaveTarget grant (VfsScope.grantHolder grant) path mode

let docBytes what doc =
    let size = VfsScope.documentSize doc |> ok (what + " size")
    VfsScope.readDocument doc 0L (int size) |> ok what
let liveBytes what file =
    let size = VfsScope.openFileSize file |> ok (what + " size")
    VfsScope.readOpenFile file 0L (int size) |> ok what

let write draft offset data = VfsScope.writeDraft draft offset data |> ok "write draft"
let draftWith doc offset data =
    let draft = VfsScope.beginDraft doc |> ok "begin draft"
    write draft offset data
    draft
let commit what draft = VfsScope.commitDraft draft |> ok what

let saveInto (data: byte[]) target =
    VfsScope.beginSave target
    |> thenDo (fun draft ->
        VfsScope.writeDraft draft 0L data |> thenDo (fun () -> VfsScope.commitDraft draft))
let saveAs grant path mode data = openTarget grant path mode |> thenDo (saveInto data)

let original = pattern 1500 1

// ---- Identity ----

let renames () =
    let w = world 512
    let v = w.Volume
    mkdir v "work/docs"
    let id = put v "work/docs/note" original
    tag v id
    put v "work/docs/sibling" (pattern 600 2) |> ignore
    let a, b = grantOn w.A 1L "work" rw, grantOn w.B 2L "work" rw

    let doc = openDoc a "docs/note" rw
    let live = openLive b "docs/note"
    let sibling = openDoc a "docs/sibling" rw
    let frozen = VfsScope.delegateDocument doc 9L ro |> ok "delegate"
    let elsewhere = openDoc b "docs/note" rw
    let competitor = draftWith elsewhere 0L (pattern 50 3)
    let rival = draftWith doc 10L (pattern 50 4)
    let draft = draftWith doc 500L (pattern 700 5)

    let follows what =
        for name, handle in [ "document", doc; "delegate", frozen; "other provider", elsewhere ] do
            sameBytes $"{what}: {name}" original (docBytes what handle)
        sameBytes (what + ": live file") original (liveBytes what live)

    // Both times something else takes the old name.
    let decoy = pattern 1500 6
    VfsScope.rename b "docs/note" "docs/moved" |> ok "rename file"
    VfsScope.write b "docs/note" decoy |> ok "recreate old name"
    follows "file renamed"
    move v "work/docs" "work/papers" false
    mkdir v "work/docs"
    put v "work/docs/moved" decoy |> ignore
    follows "ancestor renamed"

    let after = patched original 500 (pattern 700 5)
    commit "commit by id" draft
    checkIdentity "committed" v "work/papers/moved" id
    sameBytes "committed file" after (contents v "work/papers/moved")
    sameBytes "originating document" after (docBytes "originating document" doc)
    sameBytes "live file after commit" after (liveBytes "live file" live)
    untouched "stale handles" w.Disk (fun () ->
        expect "frozen delegate" VfsScope.Changed (VfsScope.readDocument frozen 0L 10)
        expect "other document" VfsScope.Changed (VfsScope.readDocument elsewhere 0L 10)
        expect "competing draft" VfsScope.Conflict (VfsScope.commitDraft competitor)
        expect "earlier draft of the same document" VfsScope.Conflict (VfsScope.commitDraft rival)
        refused "draft committed twice" (VfsScope.commitDraft draft))
    for path in [ "work/docs/moved"; "work/papers/note" ] do sameBytes path decoy (contents v path)

    // The origin has advanced and an unrelated document never noticed.
    commit "second commit" (draftWith doc 0L (pattern 20 7))
    sameBytes "second commit" (patched after 0 (pattern 20 7)) (contents v "work/papers/moved")
    sameBytes "sibling" (pattern 600 2) (docBytes "sibling" sibling)
    commit "sibling commit" (draftWith sibling 0L (pattern 30 8))
    sameBytes "sibling commit" (patched (pattern 600 2) 0 (pattern 30 8)) (contents v "work/papers/sibling")
    checkIdentity "second commit" v "work/papers/moved" id

    // Explicit ends of life.
    let unused = draftWith doc 0L (pattern 10 9)
    VfsScope.abortDraft unused
    expect "aborted draft" VfsScope.Closed (VfsScope.commitDraft unused)
    VfsScope.closeDocument sibling
    expect "closed document" VfsScope.Closed (VfsScope.readDocument sibling 0L 10)

/// Every handle is refused and nothing is written.
let allRefused what (disk: Disk) doc draft live =
    untouched what disk (fun () ->
        refused (what + ": document") (VfsScope.readDocument doc 0L 10)
        refused (what + ": commit") (VfsScope.commitDraft draft)
        refused (what + ": live file") (VfsScope.readOpenFile live 0L 10))

let outOfScope () =
    let w = world 512
    let v = w.Volume
    let grant = grantOn w.A 1L "work" rw
    mkdir v "work/box"
    for what, source, target, path in
        [ "file moved out", "work/box/a", "outside/a", "outside/a"
          "ancestor moved out", "work/box", "outside/box", "outside/box/a" ] do
        put v "work/box/a" original |> ignore
        let doc = openDoc grant "box/a" rw
        let live = openLive grant "box/a"
        let draft = draftWith doc 0L (pattern 100 2)
        move v source target false
        // Documents and drafts need a place in scope, but an opened POSIX file is
        // the object itself: it follows any move until deletion or revocation.
        untouched what w.Disk (fun () ->
            refused (what + ": document") (VfsScope.readDocument doc 0L 10)
            refused (what + ": commit") (VfsScope.commitDraft draft)
            sameBytes (what + ": live file") original (liveBytes (what + ": live file") live))
        sameBytes what original (contents v path)

let reusedIds () =
    let w = smallWorld ()
    let v = w.Volume
    let grant = grantOn w.A 1L "work" rw
    let handles path =
        let doc = openDoc grant path rw
        doc, draftWith doc 0L (pattern 100 2), openLive grant path
    let decoy = pattern 1500 3

    let id = put v "work/a" original
    let doc, draft, live = handles "a"
    reuseId v id "work/a" Jfs2.FileKind (fun () -> remove v "work/a" Jfs2.FileKind)
    put v "work/a" decoy |> same "decoy id" id
    allRefused "removed and recreated" w.Disk doc draft live
    sameBytes "recreated file" decoy (contents v "work/a")
    sameBytes "fresh document" decoy (docBytes "fresh document" (openDoc grant "a" rw))

    let victimId = put v "work/victim" original
    let sourceId = put v "work/source" (pattern 1500 4)
    let doc, draft, live = handles "victim"
    let source, sourceDraft, sourceLive = handles "source"
    // The rename must not itself reuse the victim's id for an index block.
    pinLeaf v "work/victim"
    reuseId v victimId "work/reborn" Jfs2.FileKind (fun () ->
        move v "work/source" "work/victim" true
        allRefused "replaced by a rename" w.Disk doc draft live)
    put v "work/reborn" decoy |> same "reborn id" victimId
    refused "replaced, reused: document" (VfsScope.readDocument doc 0L 10)
    refused "replaced, reused: live file" (VfsScope.readOpenFile live 0L 10)
    sameBytes "reborn file" decoy (contents v "work/reborn")
    sameBytes "replacing document" (pattern 1500 4) (docBytes "replacing document" source)
    sameBytes "replacing live file" (pattern 1500 4) (liveBytes "replacing live file" sourceLive)
    commit "commit after replacing" sourceDraft
    same "replacing id" sourceId (idOf v "work/victim")
    sameBytes "commit after replacing" (patched (pattern 1500 4) 0 (pattern 100 2)) (contents v "work/victim")

/// Every ordinary way to change a file, through the volume or another provider.
let ordinaryWrites () =
    let w = world 512
    let v = w.Volume
    let a, b = grantOn w.A 1L "work" rw, grantOn w.B 2L "work" rw
    let other = pattern 1500 5
    let long = pattern 40000 6
    let cases : (string * (int64 -> unit) * byte[]) list =
        [ "raw write", (fun id ->
            done' "raw write" (Jfs2.write v id 700L 100L (Jfs2.ofArray (pattern 100 7))) |> same "raw count" 100L),
            patched original 700 (pattern 100 7)
          // The second step is refused, but the first is already durable.
          "partial raw write", (fun id ->
            let feed = Jfs2.ofArray long
            let failing = { feed with Jfs2.Get = fun at dst offset count ->
                                                    at < 32768L && feed.Get at dst offset count }
            done' "partial write" (Jfs2.write v id 0L 40000L failing) |> same "durable prefix" 32768L),
            Array.sub long 0 32768
          "same-length replace", (fun id -> put v "work/f" other |> same "replaced id" id), other
          "scoped range write", (fun _ ->
            VfsScope.writeRange b "f" 300L (pattern 100 8) |> ok "range write" |> same "range count" 100),
            patched original 300 (pattern 100 8)
          "scoped whole write", (fun _ -> VfsScope.write b "f" other |> ok "scoped write"), other
          "raw truncate", (fun id -> done' "truncate" (Jfs2.truncate v id 700L)), Array.sub original 0 700
          "scoped truncate", (fun _ -> VfsScope.truncate b "f" 1600L |> ok "scoped truncate"),
            Array.append original (zeros 100)
          "attribute", (fun id -> done' "attribute" (Jfs2.setAttribute v id (ascii "user.new") [| 1uy |])), original ]
    for what, change, after in cases do
        let id = put v "work/f" original
        let doc = openDoc a "f" rw
        let live = openLive a "f"
        let draft = draftWith doc 0L (pattern 200 9)
        change id
        untouched what w.Disk (fun () ->
            expect (what + ": read") VfsScope.Changed (VfsScope.readDocument doc 0L 10)
            expect (what + ": commit") VfsScope.Conflict (VfsScope.commitDraft draft))
        sameBytes what after (contents v "work/f")
        sameBytes (what + ": live file") after (liveBytes what live)
        remove v "work/f" Jfs2.FileKind

// ---- Sparse drafts ----

let sparse blockSize =
    let w = world blockSize
    let v = w.Volume
    let grant = grantOn w.A 1L "work" rw
    let before = pattern 3000 1
    let id = put v "work/s" before
    tag v id
    let doc = openDoc grant "s" rw
    let live = openLive grant "s"
    let allocated = GC.GetAllocatedBytesForCurrentThread()

    let draft = VfsScope.beginDraft doc |> ok "begin sparse draft"
    let truncate size = VfsScope.truncateDraft draft size |> ok "truncate draft"
    // Two windows model the file; everything between them is a hole.
    let far = (1L <<< 34) - 200L
    let highStart = far - 1000L
    let low, high = Array.append before (zeros 1096), zeros 3000
    let edit (window: byte[]) start at (data: byte[]) =
        write draft (start + int64 at) data
        Array.blit data 0 window at data.Length

    edit low 0L 100 (pattern 10 2)
    edit low 0L 505 (pattern 1031 3)      // straddles two boundaries
    edit low 0L 1000 (pattern 100 4)      // overlaps the previous one
    edit low 0L 2200 (pattern 300 5)
    truncate 1300L
    Array.fill low 1300 (low.Length - 1300) 0uy
    truncate (far + 2000L)
    edit low 0L 1400 (pattern 20 6)       // in the sector the truncation cut
    edit low 0L 2100 (pattern 50 7)       // once data, now a hole
    edit high highStart 1300 (pattern 900 8)
    edit high highStart 1700 (pattern 800 9)
    truncate (far + 1000L)
    Array.fill high 2000 1000 0uy
    truncate (far + 2000L)

    let check what size (read: int64 -> int -> byte[]) =
        same (what + " size") (far + 2000L) size
        sameBytes (what + " low") low (read 0L low.Length)
        sameBytes (what + " unaligned") (Array.sub low 509 1030) (read 509L 1030)
        sameBytes (what + " hole") (zeros 3000) (read (1L <<< 33) 3000)
        sameBytes (what + " high") high (read highStart high.Length)
    let checkDoc what doc =
        check what (VfsScope.documentSize doc |> ok what) (fun at n -> VfsScope.readDocument doc at n |> ok what)
    check "draft" (VfsScope.draftSize draft |> ok "draft size") (fun at n ->
        VfsScope.readDraft draft at n |> ok "read draft")
    sameBytes "uncommitted" before (docBytes "uncommitted" doc)

    expect "negative read" VfsScope.InvalidRange (VfsScope.readDraft draft (-1L) 1)
    expect "negative count" VfsScope.InvalidRange (VfsScope.readDocument doc 0L (-1))
    expect "negative length" VfsScope.InvalidRange (VfsScope.truncateDraft draft (-1L))
    expect "overflowing write" VfsScope.InvalidRange (VfsScope.writeDraft draft Int64.MaxValue [| 1uy; 2uy |])

    commit "sparse commit" draft
    checkDoc "sparse document" doc
    check "sparse live file" (VfsScope.openFileSize live |> ok "live size") (fun at n ->
        VfsScope.readOpenFile live at n |> ok "read live")
    let used = GC.GetAllocatedBytesForCurrentThread() - allocated
    if used > 64L * 1024L * 1024L then failwithf "sparse draft: allocated %d bytes" used

    let again = openWorld (Disk(w.Disk.Flushed, blockSize))
    checkIdentity "sparse remount" again.Volume "work/s" id
    check "sparse remount" (done' "stat" (Jfs2.stat again.Volume id)).Size (readAt again.Volume id)
    checkDoc "sparse remounted document" (openDoc (grantOn again.A 1L "work" ro) "s" ro)

// ---- Authority ----

let rightsAndRevocation () =
    let w = world 512
    let v = w.Volume
    mkdir v "work/box"
    put v "work/box/a" original |> ignore
    put v "work/box/b" original |> ignore
    let top = grantOn w.A 1L "work" rw
    let narrowed parent holder rights =
        VfsScope.narrow parent holder "" rights Int64.MaxValue Int32.MaxValue |> ok "narrow"

    let reader = narrowed top 2L ro
    untouched "read-only authority" w.Disk (fun () ->
        expect "writable document" VfsScope.Denied (VfsScope.openDocument reader 2L "box/a" rw)
        expect "save target" VfsScope.Denied (openTarget reader "box/a" VfsScope.ReplaceExisting)
        let doc = openDoc reader "box/a" ro
        expect "draft" VfsScope.Denied (VfsScope.beginDraft doc)
        expect "escalation" VfsScope.Denied (VfsScope.delegateDocument doc 9L rw)
        let weaker = VfsScope.delegateDocument (openDoc top "box/a" rw) 9L ro |> ok "weaker delegate"
        sameBytes "weaker delegate" original (docBytes "weaker delegate" weaker)
        expect "draft of a weaker delegate" VfsScope.Denied (VfsScope.beginDraft weaker))

    let middle = narrowed top 3L rw
    let leaf = VfsScope.narrow middle 4L "box" rw Int64.MaxValue Int32.MaxValue |> ok "narrow leaf"
    let sibling = narrowed top 5L rw
    let doc = openDoc leaf "a" rw
    let delegated = VfsScope.delegateDocument doc 6L rw |> ok "delegate"
    let draft, delegatedDraft = draftWith doc 0L (pattern 100 2), draftWith delegated 0L (pattern 100 3)
    let live = openLive leaf "a"
    let target = openTarget leaf "new" VfsScope.CreateOnly |> ok "target"
    let siblingDoc = openDoc sibling "box/b" rw
    let siblingDraft = draftWith siblingDoc 0L (pattern 100 4)
    VfsScope.revoke middle
    untouched "ancestor revoked" w.Disk (fun () ->
        expect "revoked document" VfsScope.Revoked (VfsScope.readDocument doc 0L 10)
        expect "revoked delegate" VfsScope.Revoked (VfsScope.readDocument delegated 0L 10)
        expect "revoked live file" VfsScope.Revoked (VfsScope.readOpenFile live 0L 10)
        expect "revoked draft write" VfsScope.Revoked (VfsScope.writeDraft draft 0L [| 1uy |])
        expect "revoked commit" VfsScope.Revoked (VfsScope.commitDraft draft)
        expect "revoked delegate commit" VfsScope.Revoked (VfsScope.commitDraft delegatedDraft)
        expect "revoked save" VfsScope.Revoked (saveInto (pattern 10 5) target))
    commit "sibling commit" siblingDraft
    sameBytes "sibling commit" (patched original 0 (pattern 100 4)) (docBytes "sibling" siblingDoc)

/// Growth is charged to every lease above the handle. An excess may be reported
/// by the edit or the commit, but must be the reason nothing was stored.
let quotas () =
    let w = world 512
    let v = w.Volume
    mkdir v "work/box"
    let side = put v "work/side" (pattern 2500 1)
    put v "work/box/a" (pattern 1000 2) |> ignore
    let top = VfsScope.issueRootGrant w.A 1L "work" rw 4000L 10 |> ok "quota grant"
    let box holder bytes entries = VfsScope.narrow top holder "box" rw bytes entries |> ok "narrow box"
    let roomy, tight, crowded = box 2L 4000L 3, box 3L 1200L 3, box 4L 4000L 1
    let growTo grant size =
        VfsScope.beginDraft (openDoc grant "a" rw)
        |> thenDo (fun draft ->
            VfsScope.truncateDraft draft size |> thenDo (fun () -> VfsScope.commitDraft draft))

    untouched "over quota" w.Disk (fun () ->
        expect "ancestor quota" VfsScope.QuotaExceeded (growTo roomy 2000L)
        expect "own quota" VfsScope.QuotaExceeded (growTo tight 1300L))
    growTo tight 1200L |> ok "growth to the quota"
    // A replacement is charged only for what it adds.
    expect "replacement over quota" VfsScope.QuotaExceeded
        (saveAs roomy "a" VfsScope.ReplaceExisting (pattern 1501 3))
    sameBytes "refused replacement" (Array.append (pattern 1000 2) (zeros 200)) (contents v "work/box/a")
    saveAs roomy "a" VfsScope.ReplaceExisting (pattern 1500 3) |> ok "replacement to the quota"

    done' "free quota" (Jfs2.truncate v side 100L)
    expect "entry quota" VfsScope.EntryLimitExceeded (saveAs crowded "new" VfsScope.CreateOnly [| 1uy |])
    same "refused creation" false (exists v "work/box/new")
    saveAs roomy "new" VfsScope.CreateOnly [| 1uy |] |> ok "creation within the entry quota"

// ---- Save targets ----

let data, surprise = pattern 1200 2, pattern 1500 3
let beginOn target =
    let draft = VfsScope.beginSave target |> ok "begin save"
    same "staged size" 0L (VfsScope.draftSize draft |> ok "staged size")
    write draft 0L data
    draft

/// The parent, and the file in it, come back under the same name and id.
let recycledParents () =
    let w = smallWorld ()
    let v = w.Volume
    let grant = grantOn w.A 1L "work" rw
    let file = "work/box/f"
    for what, mode, existing in [ "create", VfsScope.CreateOnly, false; "replace", VfsScope.ReplaceExisting, true ] do
        let what = what + " under a recreated parent"
        mkdir v "work/box"
        if existing then put v file original |> ignore
        let approve () = openTarget grant "box/f" mode |> ok what
        let waiting, draft = approve (), beginOn (approve ())
        reuseId v (idOf v "work/box") "work/box" Jfs2.DirectoryKind (fun () ->
            if existing then remove v file Jfs2.FileKind
            remove v "work/box" Jfs2.DirectoryKind)
        if existing then put v file surprise |> ignore
        untouched what w.Disk (fun () ->
            refused what (VfsScope.commitDraft draft)
            refused (what + ", begun late") (saveInto data waiting))
        same what existing (exists v file)
        if existing then remove v file Jfs2.FileKind
        remove v "work/box" Jfs2.DirectoryKind

let saveTargets () =
    let w = world 512
    let v = w.Volume
    let a, b = grantOn w.A 1L "work" rw, grantOn w.B 2L "work" rw

    let target = openTarget a "fresh" VfsScope.CreateOnly |> ok "create target"
    let draft = beginOn target
    same "before the commit" false (exists v "work/fresh")
    commit "create" draft
    sameBytes "created" data (contents v "work/fresh")
    untouched "create target reused" w.Disk (fun () ->
        refused "second save" (saveInto surprise target)
        refused "second commit" (VfsScope.commitDraft draft)
        refused "create over a file" (saveAs a "fresh" VfsScope.CreateOnly surprise))

    let draft = openTarget a "raced" VfsScope.CreateOnly |> ok "raced target" |> beginOn
    VfsScope.write b "raced" surprise |> ok "surprise"
    expect "surprise file" VfsScope.Conflict (VfsScope.commitDraft draft)
    sameBytes "surprise file" surprise (contents v "work/raced")

    put v "work/old" original |> ignore
    let approve () = openTarget a "old" VfsScope.ReplaceExisting |> ok "approve"
    let waiting, draft = approve (), beginOn (approve ())
    VfsScope.writeRange b "old" 5L [| 0uy |] |> ok "alias write" |> ignore
    untouched "stale approval" w.Disk (fun () ->
        expect "alias write" VfsScope.Conflict (VfsScope.commitDraft draft)
        refused "approval before the alias write" (saveInto data waiting))

    // Same name, id and bytes again, yet the approved path was vacated meanwhile.
    put v "work/old" original |> ignore
    let waiting, draft = approve (), beginOn (approve ())
    move v "work/old" "work/away" false
    move v "work/away" "work/old" false
    untouched "renamed away and back" w.Disk (fun () ->
        expect "renamed away and back" VfsScope.Conflict (VfsScope.commitDraft draft)
        refused "approval before the renames" (saveInto data waiting))
    sameBytes "renamed away and back" original (contents v "work/old")

    // More data than the redo log could hold.
    let id = put v "work/large" original
    tag v id
    let stale = openDoc b "large" ro
    let large = pattern (120 * 512 + 100) 4
    let target = openTarget a "large" VfsScope.ReplaceExisting |> ok "large target"
    let draft = VfsScope.beginSave target |> ok "begin large save"
    same "replacement starts empty" 0L (VfsScope.draftSize draft |> ok "large staged size")
    let mutable at = 0
    for part in Array.chunkBySize 10000 large do
        write draft (int64 at) part
        at <- at + part.Length
    sameBytes "before the large save" original (contents v "work/large")
    commit "large save" draft
    refused "large target reused" (saveInto data target)
    expect "document of the replaced contents" VfsScope.Changed (VfsScope.readDocument stale 0L 10)
    for what, volume in [ "large save", v; "large save, remounted", mount (Disk(w.Disk.Flushed, 512)) ] do
        checkIdentity what volume "work/large" id
        sameBytes what large (contents volume "work/large")

// ---- Faults during a commit ----

let bystander = pattern 700 8

/// A volume with a tagged file "work/a" and an unrelated one beside it.
let faultImage blockSize =
    let w = world blockSize
    let id = put w.Volume "work/a" original
    tag w.Volume id
    put w.Volume "work/other" bystander |> ignore
    sameBytes "prepared volume" w.Disk.Latest w.Disk.Flushed
    w.Disk.Latest, id

/// One commit: how to stage it, and the file before (None = absent) and after.
type Change = { What: string; Name: string; Stage: VfsScope.Grant -> VfsScope.Draft; Before: byte[] option; After: byte[] }

let changes =
    let staged mode name data grant =
        let draft = openTarget grant name mode |> thenDo VfsScope.beginSave |> ok "stage save"
        write draft 0L data
        draft
    [ { What = "edit"; Name = "a"; Before = Some original
        After = Array.sub (patched original 500 (pattern 700 5)) 0 1100
        Stage = fun grant ->
            let draft = draftWith (openDoc grant "a" rw) 500L (pattern 700 5)
            VfsScope.truncateDraft draft 1100L |> ok "shorten"
            draft }
      { What = "replacement"; Name = "a"; Before = Some original; After = pattern 4000 6
        Stage = staged VfsScope.ReplaceExisting "a" (pattern 4000 6) }
      { What = "creation"; Name = "new"; Before = None; After = pattern 1300 7
        Stage = staged VfsScope.CreateOnly "new" (pattern 1300 7) } ]

/// Recover a surviving medium, check what must never change, and return the file.
let observe what blockSize id name (image: byte[]) =
    let v = mount (Disk(image, blockSize))
    checkIdentity what v "work/a" id
    sameBytes (what + ": bystander") bystander (contents v "work/other")
    if exists v ("work/" + name) then Some (contents v ("work/" + name)) else None

let survivors (disk: Disk) =
    [ "cache kept", disk.Latest; "newest kept", disk.FlushedAndNewest; "cache lost", disk.Flushed ]

let commitFaults blockSize =
    let image, id = faultImage blockSize
    for change in changes do
        let holds what expected medium =
            let what = $"{change.What}, {what}, {blockSize}"
            if observe what blockSize id change.Name medium <> expected then failwithf "%s: wrong contents" what
        let start () =
            let w = openWorld (Disk(image, blockSize))
            let top = grantOn w.A 1L "work" rw
            let grant = VfsScope.narrow top 2L "" rw Int64.MaxValue Int32.MaxValue |> ok "narrow"
            let draft = change.Stage grant
            w.Disk.Arm Int32.MaxValue
            w, top, grant, draft

        // Authority lost while the log is prepared must stop the publication. In a
        // larger block the header is merged by one more read, after the barrier.
        let moments = if blockSize > 512 then [ false; true ] else [ false ]
        for merging, ancestor in List.allPairs moments [ false; true ] do
            let w, top, grant, draft = start ()
            let revoke () = VfsScope.revoke (if ancestor then top else grant)
            if merging then w.Disk.OnHeaderRead <- revoke
            else w.Disk.OnFlush <- fun n -> if n = 1 then revoke ()
            let revoked = if merging then "revoked while merging the header" else "revoked while preparing"
            expect revoked VfsScope.Revoked (VfsScope.commitDraft draft)
            if w.Disk.Flushes = 0 then failwithf "%s: no barrier was reached" revoked
            for what, medium in survivors w.Disk do holds (revoked + ", " + what) change.Before medium
            // Only that grant has died, not the volume.
            commit "commit by another grant" (change.Stage (grantOn w.B 3L "work" rw))
            holds "committed by another grant" (Some change.After) w.Disk.Flushed

        let w, _, grant, draft = start ()
        w.Disk.FailFlush <- 1
        match VfsScope.commitDraft draft with
        | VfsScope.Err e when e <> VfsScope.Uncertain -> ()
        | other -> failwithf "%s: failed preparation gave %A" change.What other
        for what, medium in survivors w.Disk do holds ("unpublished, " + what) change.Before medium
        commit "retry" (change.Stage grant)
        holds "retried" (Some change.After) w.Disk.Flushed

        // The published header (2), the checkpoint (3) and the cleared header (4).
        for flush, cacheLost in [ 2, change.Before; 3, Some change.After; 4, Some change.After ] do
            let what = $"flush {flush} failed"
            let w, _, grant, draft = start ()
            let doc = openDoc grant "a" rw
            let live = openLive grant "a"
            w.Disk.FailFlush <- flush
            expect what VfsScope.Uncertain (VfsScope.commitDraft draft)
            // The device works again, but the volume must stay closed to everything.
            let writes = w.Disk.Writes
            let checkDead what =
                refused (what + ": commit") (VfsScope.commitDraft draft)
                refused (what + ": document") (VfsScope.readDocument doc 0L 10)
                refused (what + ": draft") (VfsScope.beginDraft doc)
                refused (what + ": live file") (VfsScope.readOpenFile live 0L 10)
                refused (what + ": save") (saveAs grant "later" VfsScope.CreateOnly [| 1uy |])
                refused (what + ": write") (VfsScope.write grant "other" [| 1uy |])
            checkDead what
            match Jfs2.write w.Volume id 0L 1L (Jfs2.ofArray [| 1uy |]) with
            | Error Jfs2.Uncertain -> ()
            | other -> failwithf "%s: raw write gave %A" what other
            same (what + ": later writes") writes w.Disk.Writes
            holds (what + ", cache kept") (Some change.After) w.Disk.Latest
            holds (what + ", cache lost") cacheLost w.Disk.Flushed

            // Reopening the medium revives the file, never the old handles.
            Jfs2.close w.Volume
            let again = openWorld w.Disk
            checkDead (what + ", remounted")
            sameBytes (what + ", remounted") change.After
                (docBytes what (openDoc (grantOn again.A 1L "work" rw) change.Name rw))

/// Lose power after every write of a commit. Whatever survives must hold either
/// version complete, and the reported result must not promise otherwise.
let powerLoss blockSize =
    let image, id = faultImage blockSize
    for change in changes do
        let rec cutAfter k =
            if k > 500 then failwithf "%s: commit does not end" change.What
            let w = openWorld (Disk(image, blockSize))
            let draft = change.Stage (grantOn w.A 1L "work" rw)
            w.Disk.Arm k
            let result = VfsScope.commitDraft draft
            let before, after = change.Before, Some change.After
            let allowed =
                match result with
                | VfsScope.Ok () when not w.Disk.Cut -> [ after ]
                | VfsScope.Err VfsScope.Uncertain when w.Disk.Cut -> [ before; after ]
                | VfsScope.Err _ when w.Disk.Cut -> [ before ]
                | other -> failwithf "%s: cut after %d writes gave %A" change.What k other
            for survivor, medium in survivors w.Disk do
                let what = $"{change.What} cut after {k} writes, {survivor}, {blockSize}"
                let found = observe what blockSize id change.Name medium
                if not (List.contains found allowed) then failwithf "%s: wrong contents after %A" what result
            if w.Disk.Cut then cutAfter (k + 1)
        cutAfter 0

let remount () =
    let w = world 512
    let id = put w.Volume "work/a" original
    tag w.Volume id
    let grant = grantOn w.A 1L "work" rw
    let doc = openDoc grant "a" rw
    let draft = draftWith doc 0L (pattern 100 2)
    let live = openLive grant "a"
    let target = openTarget grant "a" VfsScope.ReplaceExisting |> ok "target"
    let checkDead what =
        allRefused what w.Disk doc draft live
        refused (what + ": save target") (saveInto (pattern 10 3) target)
    Jfs2.close w.Volume
    checkDead "closed"
    let again = openWorld w.Disk
    checkDead "remounted"
    checkIdentity "remounted" again.Volume "work/a" id
    sameBytes "remounted" original (contents again.Volume "work/a")

// ---- Trusted mount checks and adapters ----

/// The marker and the root audit are read from a volume before its activation.
let preactivation () =
    let disk = Disk(zeros (1024 * 512), 512)
    done' "format" (Jfs2.format disk.Device)
    let v = mount disk
    let recovered () =
        match done' "recover" (Jfs2.recover (Disk(disk.Latest, 512)).Device room) with
        | Some fresh -> fresh
        | None -> failwith "recover: volume is blank"
    let marker = ascii "rbt marker"
    let checkMarker what expected =
        same ("marker " + what) expected (done' what (Jfs2.rootMarker (recovered ()) (ascii "marker") marker))
    let refusedAudit what (result: Result<unit, Jfs2.ErrorCode>) =
        match result with
        | Error _ -> ()
        | Ok () -> failwithf "%s: expected a refusal, got success" what
    let auditDocuments () = Jfs2.auditRoot (recovered ()) (fun name -> name = ascii "Documents")

    checkMarker "missing" false
    for what, data, expected in
        [ "of other bytes", ascii "rbt Marker", false
          "too short", ascii "rbt marke", false
          "too long", ascii "rbt marker!", false
          "exact", marker, true ] do
        put v "marker" data |> ignore
        checkMarker what expected

    // Only top-level names are restricted, so a nested "Other" is fine.
    mkdir v "Documents"
    mkdir v "Documents/Other"
    mkdir v "Documents/Other/deep"
    put v "Documents/Other/deep/note" original |> ignore
    done' "audit of Documents" (auditDocuments ())
    refusedAudit "legacy audit of Documents" (Jfs2.audit (recovered ()) false)
    mkdir v "Other"
    refusedAudit "audit of another directory" (auditDocuments ())

let trustedAdapters () =
    let w = world 512
    let v = w.Volume
    mkdir v "work/box"
    put v "work/box/a" original |> ignore
    put v "work/box/b" original |> ignore
    let hooks = Jfs2.documentHooks v (fun () -> true)
    let revision name =
        let stamp : VfsScope.DocumentStamp = hooks.Probe [| "work"; "box"; name |] |> ok ("probe " + name)
        stamp.Revision
    let resolves what expected revision =
        same what expected (Jfs2.resolveRevision v revision |> ok what)

    // Nothing is written between the probes, so both see one volume sequence.
    let a, b = revision "a", revision "b"
    if a = b then failwithf "two files share revision %d" a
    resolves "resolved a" [| "work"; "box"; "a" |] a
    resolves "resolved b" [| "work"; "box"; "b" |] b
    move v "work/box/a" "outside/moved" false
    resolves "renamed file" [| "outside"; "moved" |] a
    move v "work/box" "work/crate" false
    resolves "renamed ancestor" [| "work"; "crate"; "b" |] b
    done' "ordinary write" (Jfs2.write v (idOf v "outside/moved") 0L 1L (Jfs2.ofArray [| 0uy |])) |> ignore
    refused "revision of a written file" (Jfs2.resolveRevision v a)
    resolves "revision of its neighbour" [| "work"; "crate"; "b" |] b

    let stamp what = Jfs2.directoryStamp v [| "work"; "crate" |] |> ok what
    let before = stamp "directory stamp"
    done' "child write" (Jfs2.write v (idOf v "work/crate/b") 0L 100L (Jfs2.ofArray (pattern 100 2))) |> ignore
    put v "work/crate/b" (pattern 4000 3) |> ignore
    same "stamp after child writes" before (stamp "stamp after child writes")
    move v "work" "away" false
    refused "stamp of a vacated path" (Jfs2.directoryStamp v [| "work"; "crate" |])
    move v "away" "work" false
    if stamp "stamp after renames" = before then failwith "directory stamp survived an ancestor rename"

/// A conflict publishes nothing, but the staged bytes stay readable until the abort.
let conflictRetention () =
    let w = world 512
    let v = w.Volume
    let a, b = grantOn w.A 1L "work" rw, grantOn w.B 2L "work" rw
    put v "work/a" original |> ignore
    let staged, foreign = pattern 300 2, pattern 20 3
    // Staging past the old end makes the draft's size differ from the file's.
    let draft = draftWith (openDoc a "a" rw) 1400L staged
    VfsScope.writeRange b "a" 1450L foreign |> ok "foreign write" |> same "foreign count" 20
    untouched "conflict" w.Disk (fun () ->
        expect "conflict" VfsScope.Conflict (VfsScope.commitDraft draft)
        same "retained size" 1700L (VfsScope.draftSize draft |> ok "retained size")
        sameBytes "retained bytes" staged (VfsScope.readDraft draft 1400L 300 |> ok "retained bytes")
        sameBytes "retained changed range" (Array.sub staged 50 20)
            (VfsScope.readDraft draft 1450L 20 |> ok "retained changed range")
        // Unstaged bytes could only come from the newer revision.
        expect "mixed read" VfsScope.Changed (VfsScope.readDraft draft 1300L 200)
        VfsScope.abortDraft draft
        expect "aborted size" VfsScope.Closed (VfsScope.draftSize draft)
        expect "aborted read" VfsScope.Closed (VfsScope.readDraft draft 1400L 300)
        expect "aborted commit" VfsScope.Closed (VfsScope.commitDraft draft))
    sameBytes "foreign contents" (patched original 1450 foreign) (contents v "work/a")

renames ()
outOfScope ()
reusedIds ()
ordinaryWrites ()
rightsAndRevocation ()
quotas ()
recycledParents ()
saveTargets ()
remount ()
preactivation ()
trustedAdapters ()
for blockSize in [ 512; 4096 ] do
    sparse blockSize
    commitFaults blockSize
    powerLoss blockSize
conflictRetention ()
printfn "PASS: JFS2 documents, drafts, save targets and live files"

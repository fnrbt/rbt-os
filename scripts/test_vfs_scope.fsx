#load "../lib/storage/VfsScope.fs"
open System
open VfsScope

// ============================================================================
// In-memory transactional BackingStore with snapshot/reopen (mimics JFS
// atomic commit + mount/replay) and optional fault injection.
// ============================================================================
type MemNode =
    | MemDir of children: (string * MemNode) list ref
    | MemFile of data: byte[] ref

let private cloneNode node =
    let rec go n =
        match n with
        | MemFile d -> MemFile (ref (Array.copy d.Value))
        | MemDir cs ->
            let copied = cs.Value |> List.map (fun (k, v) -> (k, go v))
            MemDir (ref copied)
    go node

type MemFs(initialRoot: MemNode) =
    let mutable root = cloneNode initialRoot
    let mutable failNextWrite = false
    let mutable writeCalls = 0
    let mutable deleteCalls = 0
    let mutable mkdirCalls = 0

    let lookup (segs: string[]) =
        let mutable cur = Some root
        let mutable i = 0
        while i < segs.Length && cur.IsSome do
            match cur.Value with
            | MemDir cs ->
                cur <- cs.Value |> List.tryFind (fun (k, _) -> k = segs.[i]) |> Option.map snd
            | MemFile _ ->
                cur <- None
            i <- i + 1
        cur

    let lookupParent (segs: string[]) =
        if segs.Length = 0 then None
        else
            let parentSegs = Array.sub segs 0 (segs.Length - 1)
            let name = segs.[segs.Length - 1]
            match lookup parentSegs with
            | Some (MemDir cs) -> Some (cs, name)
            | _ -> None

    member _.SetFailNextWrite(v: bool) = failNextWrite <- v
    member _.WriteCalls = writeCalls
    member _.DeleteCalls = deleteCalls
    member _.MkdirCalls = mkdirCalls
    member _.Snapshot() : MemNode = cloneNode root
    member _.ResetCounters() =
        writeCalls <- 0
        deleteCalls <- 0
        mkdirCalls <- 0

    member _.SeedDir(segs: string[]) =
        let mutable cur = root
        for seg in segs do
            match cur with
            | MemDir cs ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = seg) with
                | Some (_, MemDir sub) -> cur <- MemDir sub
                | Some (_, MemFile _) -> failwithf "SeedDir collision with file: %s" seg
                | None ->
                    let sub = MemDir (ref [])
                    cs.Value <- (seg, sub) :: cs.Value
                    cur <- sub
            | MemFile _ -> failwith "SeedDir parent is file"

    member _.Store : BackingStore =
        { Stat = fun segs ->
            match lookup segs with
            | None -> Err NotFound
            | Some (MemDir _) -> Ok { Kind = Dir; Size = 0L }
            | Some (MemFile d) -> Ok { Kind = File; Size = int64 d.Value.Length }
          List = fun segs ->
            match lookup segs with
            | None -> Err NotFound
            | Some (MemFile _) -> Err NotDirectory
            | Some (MemDir cs) ->
                let entries =
                    cs.Value
                    |> List.sortBy fst
                    |> List.map (fun (name, node) ->
                        match node with
                        | MemDir _ -> { Name = name; Kind = Dir; Size = 0L }
                        | MemFile d -> { Name = name; Kind = File; Size = int64 d.Value.Length })
                    |> Array.ofList
                Ok entries
          ReadFile = fun segs ->
            match lookup segs with
            | None -> Err NotFound
            | Some (MemDir _) -> Err IsDirectory
            | Some (MemFile d) -> Ok (Array.copy d.Value)
          WriteFile = fun segs data ->
            writeCalls <- writeCalls + 1
            if failNextWrite then
                failNextWrite <- false
                Err BackendError
            else
                match lookupParent segs with
                | None -> Err NotFound
                | Some (cs, name) ->
                    match cs.Value |> List.tryFind (fun (k, _) -> k = name) with
                    | Some (_, MemDir _) -> Err IsDirectory
                    | Some (_, MemFile d) ->
                        d.Value <- Array.copy data
                        Ok ()
                    | None ->
                        cs.Value <- (name, MemFile (ref (Array.copy data))) :: cs.Value
                        Ok ()
          Delete = fun segs ->
            deleteCalls <- deleteCalls + 1
            match lookupParent segs with
            | None -> Err NotFound
            | Some (cs, name) ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = name) with
                | None -> Err NotFound
                | Some (_, MemDir sub) when sub.Value.Length > 0 -> Err NotEmpty
                | Some _ ->
                    cs.Value <- cs.Value |> List.filter (fun (k, _) -> k <> name)
                    Ok ()
          Mkdir = fun segs ->
            mkdirCalls <- mkdirCalls + 1
            match lookupParent segs with
            | None -> Err NotFound
            | Some (cs, name) ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = name) with
                | Some _ -> Err AlreadyExists
                | None ->
                    cs.Value <- (name, MemDir (ref [])) :: cs.Value
                    Ok () }

// ============================================================================
// Assertion helpers
// ============================================================================
let mutable passed = 0
let assertEq label expected actual =
    if expected <> actual then
        failwithf "FAIL [%s]: expected %A, got %A" label expected actual
    passed <- passed + 1

let assertTrue label cond =
    if not cond then
        failwithf "FAIL [%s]: condition was false" label
    passed <- passed + 1

let expectOk label res =
    match res with
    | Ok v ->
        passed <- passed + 1
        v
    | Err e -> failwithf "FAIL [%s]: expected Ok, got Err %A" label e

let expectErr label expectedErr res =
    match res with
    | Ok v -> failwithf "FAIL [%s]: expected Err %A, got Ok %A" label expectedErr v
    | Err e ->
        if e <> expectedErr then
            failwithf "FAIL [%s]: expected Err %A, got Err %A" label expectedErr e
        passed <- passed + 1

let bytes (s: string) = System.Text.Encoding.ASCII.GetBytes(s)
let text (b: byte[]) = System.Text.Encoding.ASCII.GetString(b)
let fill (n: int) (b: byte) = Array.create n b

// ============================================================================
// Test 1: Disjoint subtree isolation between two independent client grants
// ============================================================================
let fs = MemFs(MemDir (ref []))
fs.SeedDir [| "appA" |]
fs.SeedDir [| "appB" |]
fs.SeedDir [| "appA"; "sub" |]

let prov = createProvider fs.Store
let grantA = expectOk "issue A" (issueRootGrant prov 1001L "appA" ReadWrite 1024L 16)
let grantB = expectOk "issue B" (issueRootGrant prov 2002L "appB" ReadWrite 1024L 16)

assertEq "grantA root" "appA" (grantRoot grantA)
assertEq "grantB root" "appB" (grantRoot grantB)
assertEq "grantA holder" 1001L (grantHolder grantA)
assertEq "grantB holder" 2002L (grantHolder grantB)
assertTrue "distinct generations" (grantGeneration grantA <> grantGeneration grantB)

expectOk "A write hello" (write grantA "hello.txt" (bytes "alpha"))
expectOk "B write secret" (write grantB "secret.txt" (bytes "bravo-secret"))

assertEq "A reads own" "alpha" (text (expectOk "A read hello" (read grantA "hello.txt")))
assertEq "B reads own" "bravo-secret" (text (expectOk "B read secret" (read grantB "secret.txt")))

// Cross-subtree attempts must fail with zero side effects.
expectErr "A cannot read B by name" NotFound (read grantA "secret.txt")
expectErr "A cannot stat B by name" NotFound (stat grantA "secret.txt")
expectErr "A cannot delete B by name" NotFound (delete grantA "secret.txt")
expectErr "A cannot read B via ../" InvalidPath (read grantA "../appB/secret.txt")
expectErr "A cannot write B via ../" InvalidPath (write grantA "../appB/secret.txt" (bytes "pwn"))
expectErr "A cannot delete B via ../" InvalidPath (delete grantA "../appB/secret.txt")
expectErr "A cannot read B via abs" InvalidPath (read grantA "/appB/secret.txt")
expectErr "A cannot write B via abs" InvalidPath (write grantA "/appB/secret.txt" (bytes "pwn"))
expectErr "A cannot delete B via abs" InvalidPath (delete grantA "/appB/secret.txt")
expectErr "A cannot list B via ../" InvalidPath (list grantA "../appB")
expectErr "A cannot list B via abs" InvalidPath (list grantA "/appB")

// Confirm listings are strictly scoped.
let listA = expectOk "list A" (list grantA "")
assertEq "A list count" 2 listA.Length
assertEq "A list[0]" "hello.txt" listA.[0].Name
assertEq "A list[1]" "sub" listA.[1].Name

let listB = expectOk "list B" (list grantB "")
assertEq "B list count" 1 listB.Length
assertEq "B list[0]" "secret.txt" listB.[0].Name

// Confirm B's file is completely untouched.
assertEq "B untouched" "bravo-secret" (text (expectOk "B verify" (read grantB "secret.txt")))

// ============================================================================
// Test 2: Path traversal and malformed path validation
// ============================================================================
let badPaths = [
    ".."
    "../"
    "../appB/secret.txt"
    "sub/../../appB/secret.txt"
    "sub/../hello.txt"
    "sub/.."
    "/"
    "/other"
    "/appA/hello.txt"
    "a\\b"
    "..\\appB\\secret.txt"
    "sub\\..\\hello.txt"
    "sub/file\\x"
    "sub/"
    "sub//x"
    "//sub"
    "a\000b"
    "hello\000.txt"
    "a\nb"
    "a\tb"
    String.replicate 256 "x"
]

fs.ResetCounters()
for p in badPaths do
    expectErr (sprintf "read reject %A" p) InvalidPath (read grantA p)
    expectErr (sprintf "write reject %A" p) InvalidPath (write grantA p (bytes "x"))
    expectErr (sprintf "delete reject %A" p) InvalidPath (delete grantA p)
    expectErr (sprintf "mkdir reject %A" p) InvalidPath (mkdir grantA p)
    expectErr (sprintf "list reject %A" p) InvalidPath (list grantA p)
    expectErr (sprintf "stat reject %A" p) InvalidPath (stat grantA p)
assertEq "no backend writes on bad paths" 0 fs.WriteCalls
assertEq "no backend deletes on bad paths" 0 fs.DeleteCalls
assertEq "no backend mkdirs on bad paths" 0 fs.MkdirCalls

// Empty and "." are rejected for file/mutation ops, allowed for list/stat/narrow.
for rootAlias in [ ""; "." ] do
    expectErr (sprintf "read root %A" rootAlias) InvalidPath (read grantA rootAlias)
    expectErr (sprintf "write root %A" rootAlias) InvalidPath (write grantA rootAlias (bytes "x"))
    expectErr (sprintf "delete root %A" rootAlias) InvalidPath (delete grantA rootAlias)
    expectErr (sprintf "mkdir root %A" rootAlias) InvalidPath (mkdir grantA rootAlias)
    let _ = expectOk (sprintf "list root %A" rootAlias) (list grantA rootAlias)
    let s = expectOk (sprintf "stat root %A" rootAlias) (stat grantA rootAlias)
    assertEq (sprintf "stat root kind %A" rootAlias) Dir s.Kind

// "." segments strictly inside the granted subtree normalize cleanly.
expectOk "write via ./sub/./n.txt" (write grantA "./sub/./n.txt" (bytes "inside"))
assertEq "read normalized" "inside" (text (expectOk "read sub/n.txt" (read grantA "sub/n.txt")))
expectOk "delete normalized" (delete grantA "sub/./n.txt")

let longName = String.replicate 255 "k"
expectOk "write 255-byte name" (write grantA longName (bytes "ok"))
expectOk "delete 255-byte name" (delete grantA longName)

// A sparse extension is charged before allocating; a rejected write cannot
// modify the previous contents. Exercise both atomic rename modes.
let streams = expectOk "stream grant" (issueRootGrant (createMemProvider ()) 484L "" ReadWrite 20L 4)
expectOk "stream dir" (mkdir streams "d")
expectOk "seed stream" (write streams "tmp" [| 1uy; 2uy |])
assertEq "extension written" 1 (expectOk "extend with gap" (writeRange streams "tmp" 4L [| 3uy |]))
expectErr "sparse quota above 4 GiB" QuotaExceeded (writeRange streams "tmp" 4294967296L [| 9uy |])
expectErr "range addition overflow" BackendError (writeRange streams "tmp" Int64.MaxValue [| 9uy |])
assertEq "range past 4 GiB" [||] (expectOk "read after EOF" (readRange streams "tmp" 4294967296L 1))
expectOk "seed destination" (write streams "d/file" [| 8uy |])
expectErr "no clobber" AlreadyExists (rename streams "tmp" "d/file")
assertEq "destination preserved" [| 8uy |] (expectOk "unchanged" (read streams "d/file"))
expectOk "replace across dirs" (renameReplace streams "tmp" "d/file")
expectErr "old name removed" NotFound (stat streams "tmp")
assertEq "sparse contents" [| 1uy; 2uy; 0uy; 0uy; 3uy |] (expectOk "new name" (read streams "d/file"))

// Depth > 32 rejected.
let deep33 = Array.create 33 "d" |> String.concat "/"
expectErr "depth 33 rejected" InvalidPath (read grantA deep33)

// ============================================================================
// Test 3: Read-only grant denies all mutations with no side effects
// ============================================================================
let roA = expectOk "narrow RO" (narrow grantA 1003L "" ReadOnly 1024L 16)
assertEq "roA rights" ReadOnly (grantRights roA)
assertEq "roA read" "alpha" (text (expectOk "roA read hello" (read roA "hello.txt")))
let _ = expectOk "roA list" (list roA "")
let _ = expectOk "roA stat" (stat roA "hello.txt")

fs.ResetCounters()
expectErr "roA deny new write" Denied (write roA "new.txt" (bytes "no"))
expectErr "roA deny overwrite" Denied (write roA "hello.txt" (bytes "nope"))
expectErr "roA deny delete" Denied (delete roA "hello.txt")
expectErr "roA deny mkdir" Denied (mkdir roA "newdir")
assertEq "roA zero write calls" 0 fs.WriteCalls
assertEq "roA zero delete calls" 0 fs.DeleteCalls
assertEq "roA zero mkdir calls" 0 fs.MkdirCalls
assertEq "hello untouched after RO attempts" "alpha" (text (expectOk "verify hello" (read grantA "hello.txt")))

// ============================================================================
// Test 4: Byte quota and entry-count quota enforcement
// ============================================================================
fs.SeedDir [| "qdir" |]
let qg = expectOk "issue quota grant" (issueRootGrant prov 3003L "qdir" ReadWrite 100L 3)

// At limit succeeds (60 + 40 = 100).
expectOk "q write 60" (write qg "f1" (fill 60 0x41uy))
expectOk "q write 40 (exact 100)" (write qg "f2" (fill 40 0x42uy))

// +1 byte over limit fails with NO partial write (new file).
fs.ResetCounters()
expectErr "q new +1 fails" QuotaExceeded (write qg "f3" [| 0x43uy |])
assertEq "q new +1 no backend write" 0 fs.WriteCalls
expectErr "q f3 absent" NotFound (stat qg "f3")

// +1 byte over limit fails with NO partial write (overwrite).
fs.ResetCounters()
expectErr "q overwrite +1 fails" QuotaExceeded (write qg "f1" (fill 61 0x58uy))
assertEq "q overwrite +1 no backend write" 0 fs.WriteCalls
let f1After = expectOk "q read f1 after denied overwrite" (read qg "f1")
assertEq "q f1 len unchanged" 60 f1After.Length
assertEq "q f1 byte unchanged" 0x41uy f1After.[0]

// Overwriting at exact same size (0 delta) succeeds.
expectOk "q overwrite same size" (write qg "f1" (fill 60 0x44uy))
assertEq "q f1 updated" 0x44uy (expectOk "q read f1 updated" (read qg "f1")).[0]

// Overwriting with smaller size shrinks & frees quota delta accurately (60 -> 20 frees 40).
expectOk "q shrink f1 to 20" (write qg "f1" (fill 20 0x45uy))
let f1Shrunk = expectOk "q stat f1 shrunk" (stat qg "f1")
assertEq "q f1 shrunk size" 20L f1Shrunk.Size

// 40 bytes are free now; write 40-byte file f3 (now 20+40+40=100, entries=3/3).
expectOk "q write f3 40 (exact 100, entries 3/3)" (write qg "f3" (fill 40 0x46uy))

// Entry quota (3/3) rejects a new 0-byte file AND mkdir, but allows overwriting existing file.
expectErr "q entry limit on 0-byte file" EntryLimitExceeded (write qg "f4" [||])
expectErr "q entry limit on mkdir" EntryLimitExceeded (mkdir qg "sub")
expectOk "q overwrite existing at entry limit" (write qg "f3" (fill 40 0x47uy))

// Truncating f3 to 0 bytes frees 40 bytes while keeping entry count at 3.
expectOk "q truncate f3 to 0" (write qg "f3" [||])
assertEq "q f3 size 0" 0L (expectOk "q stat f3 0" (stat qg "f3")).Size
expectOk "q grow f2 by 40" (write qg "f2" (fill 80 0x48uy))
expectErr "q grow f2 by 41 fails" QuotaExceeded (write qg "f2" (fill 81 0x49uy))

// Deleting f3 frees an entry slot so mkdir succeeds.
expectOk "q delete f3" (delete qg "f3")
expectOk "q mkdir after delete" (mkdir qg "sub")

// ============================================================================
// Test 5: narrow cannot escalate rights/quota and enforces parent quota
// ============================================================================
fs.SeedDir [| "parent" |]
fs.SeedDir [| "parent"; "child" |]
let pg = expectOk "issue parent" (issueRootGrant prov 4001L "parent" ReadWrite 100L 5)
expectOk "parent sibling file 60" (write pg "sib.txt" (fill 60 0x31uy))

// Narrowing escalations must be rejected.
expectErr "narrow quota > parent" Denied (narrow pg 4002L "child" ReadWrite 101L 5)
expectErr "narrow entries > parent" Denied (narrow pg 4002L "child" ReadWrite 50L 6)
expectErr "narrow negative quota" Denied (narrow pg 4002L "child" ReadWrite -1L 5)
expectErr "narrow negative entries" Denied (narrow pg 4002L "child" ReadWrite 50L -1)
expectErr "narrow escape .." InvalidPath (narrow pg 4002L "../appB" ReadWrite 50L 2)
expectErr "narrow missing dir" NotFound (narrow pg 4002L "nope" ReadWrite 50L 2)
expectErr "narrow file not dir" NotDirectory (narrow pg 4002L "sib.txt" ReadWrite 50L 2)

// Valid narrowed child (60B quota, 3 entries).
let cg = expectOk "narrow child" (narrow pg 4002L "child" ReadWrite 60L 3)
assertEq "child root" "parent/child" (grantRoot cg)
expectErr "child cannot read parent sib" NotFound (read cg "sib.txt")
expectErr "child cannot escape to parent" InvalidPath (read cg "../sib.txt")

// Parent already uses 60/100; child has 60B quota of its own, so 40B succeeds, 41B fails parent quota!
expectOk "child write 40 (parent=100)" (write cg "c1.txt" (fill 40 0x32uy))
expectErr "child write 41 fails parent quota" QuotaExceeded (write cg "c2.txt" [| 0x33uy |])
expectErr "child c2 absent" NotFound (stat cg "c2.txt")

// Narrow RO -> RW escalation denied.
let cro = expectOk "narrow child RO" (narrow cg 4003L "" ReadOnly 40L 2)
expectErr "RO cannot narrow to RW" Denied (narrow cro 4004L "" ReadWrite 40L 2)
expectErr "RO child cannot write" Denied (write cro "c1.txt" [| 0x00uy |])

// ============================================================================
// Test 6: revoke cascades to children, leaves siblings intact; retire kills all
// ============================================================================
let sibA = expectOk "issue sibA" (issueRootGrant prov 5001L "appA" ReadWrite 1024L 16)
let sibAChild = expectOk "narrow sibAChild" (narrow sibA 5002L "sub" ReadWrite 256L 8)
let sibACopy = sibA // retain stale copy before revoke
let sibB = expectOk "issue sibB" (issueRootGrant prov 5003L "appB" ReadWrite 1024L 16)

// Revoking child does not disturb parent or sibling.
let child2 = expectOk "narrow child2" (narrow sibA 5004L "sub" ReadOnly 64L 4)
revoke child2
assertTrue "child2 revoked" (not (isLive child2))
expectErr "child2 read revoked" Revoked (read child2 "x")
assertTrue "sibA still live" (isLive sibA)
assertTrue "sibAChild still live" (isLive sibAChild)

// Revoking sibA invalidates sibA, its retained copy, AND sibAChild, but NOT sibB.
revoke sibA
assertTrue "sibA dead" (not (isLive sibA))
assertTrue "sibACopy dead" (not (isLive sibACopy))
assertTrue "sibAChild dead" (not (isLive sibAChild))
assertTrue "sibB still live" (isLive sibB)

fs.ResetCounters()
expectErr "revoked list" Revoked (list sibACopy "")
expectErr "revoked stat" Revoked (stat sibACopy "hello.txt")
expectErr "revoked read" Revoked (read sibACopy "hello.txt")
expectErr "revoked write" Revoked (write sibACopy "hello.txt" (bytes "bad"))
expectErr "revoked delete" Revoked (delete sibACopy "hello.txt")
expectErr "revoked mkdir" Revoked (mkdir sibACopy "x")
expectErr "revoked narrow" Revoked (narrow sibACopy 5099L "" ReadOnly 1L 1)
expectErr "cascaded child write" Revoked (write sibAChild "x" (bytes "bad"))
assertEq "zero writes on revoked" 0 fs.WriteCalls
assertEq "zero deletes on revoked" 0 fs.DeleteCalls
assertEq "zero mkdirs on revoked" 0 fs.MkdirCalls

// Sibling B keeps working completely normally.
expectOk "sibB write" (write sibB "after.txt" (bytes "still-alive"))
assertEq "sibB read" "still-alive" (text (expectOk "sibB read" (read sibB "after.txt")))

// ============================================================================
// Test 7: Backend failure leaves state & quota intact; persistence across reopen
// ============================================================================
fs.SetFailNextWrite true
expectErr "backend failure propagates" BackendError (write sibB "after.txt" (bytes "corrupted"))
assertEq "backend failure no partial write" "still-alive" (text (expectOk "verify after backend err" (read sibB "after.txt")))

// Snapshot committed state, retire old provider, reopen fresh provider (JFS replay model).
let snap = fs.Snapshot()
retire prov
assertTrue "retired sibB dead" (not (isLive sibB))
expectErr "retired sibB read" Revoked (read sibB "after.txt")
expectErr "retired issueRootGrant" Revoked (issueRootGrant prov 6001L "appB" ReadOnly 64L 4)

let reopenedFs = MemFs(snap)
let reopenedProv = createProvider reopenedFs.Store
let reA = expectOk "reopen A" (issueRootGrant reopenedProv 7001L "appA" ReadOnly 1024L 16)
let reB = expectOk "reopen B" (issueRootGrant reopenedProv 7002L "appB" ReadWrite 1024L 16)
let reQ = expectOk "reopen Q" (issueRootGrant reopenedProv 7003L "qdir" ReadWrite 100L 3)

assertEq "reopen A hello" "alpha" (text (expectOk "reopen A read" (read reA "hello.txt")))
assertEq "reopen B secret" "bravo-secret" (text (expectOk "reopen B read secret" (read reB "secret.txt")))
assertEq "reopen B after" "still-alive" (text (expectOk "reopen B read after" (read reB "after.txt")))
// Quota state persisted across reopen: f1=20, f2=80 (100/100 bytes), sub=dir (3/3 entries).
assertEq "reopen Q f1 size" 20L (expectOk "reopen Q stat f1" (stat reQ "f1")).Size
assertEq "reopen Q f2 size" 80L (expectOk "reopen Q stat f2" (stat reQ "f2")).Size
expectErr "reopen Q still at entry limit" EntryLimitExceeded (write reQ "extra" [||])
expectErr "reopen Q still at byte limit" QuotaExceeded (write reQ "f2" (fill 81 0x50uy))
expectErr "reopen old grant rejected" Revoked (read sibB "after.txt")

// ============================================================================
// Test 8: Range requests never fall back to whole-file I/O
// ============================================================================
let maxBytes = Int64.MaxValue
let maxEntries = Int32.MaxValue
let mutable wholeCalls = 0
let mutable listCalls = 0
// Runs inside each named metadata callback.
let mutable onStat : unit -> unit = ignore
let mutable onList : unit -> unit = ignore
let mutable mutations = 0
let mutable rangeReads = 0
let mutable fakeSize = 10L
let mutable fakeReadLen : int -> int = id
let mutable fakeWriteCount : int -> int = id
let mutable fakeEntries : DirEntry[] = [| { Name = "f"; Kind = File; Size = 10L } |]
let mutate () =
    mutations <- mutations + 1
    Ok ()
let fakeStore : BackingStore =
    { Stat = fun segs ->
        onStat ()
        match segs with
        | [||] | [| "d" |] -> Ok { Kind = Dir; Size = 0L }
        | [| "f" |] -> Ok { Kind = File; Size = fakeSize }
        | _ -> Err NotFound
      List = fun segs ->
        listCalls <- listCalls + 1
        onList ()
        if segs.Length = 0 then Ok fakeEntries else Ok [||]
      ReadFile = fun _ ->
        wholeCalls <- wholeCalls + 1
        Err BackendError
      WriteFile = fun _ _ ->
        wholeCalls <- wholeCalls + 1
        mutate ()
      Delete = fun _ -> mutate ()
      Mkdir = fun _ -> mutate () }
let fakeRead (_: string[]) (_: int64) (len: int) : ScopeResult<byte[]> =
    rangeReads <- rangeReads + 1
    Ok (Array.create (fakeReadLen len) 7uy)
let fakeWrite (_: string[]) (_: int64) (data: byte[]) : ScopeResult<int> =
    mutations <- mutations + 1
    Ok (fakeWriteCount data.Length)
let fakeTruncate (_: string[]) (_: int64) : ScopeResult<unit> = mutate ()
let fakeMove (_: string[]) (_: string[]) : ScopeResult<unit> = mutate ()

let plain = expectOk "plain grant" (issueRootGrant (createProvider fakeStore) 1L "" ReadWrite 1000L 100)
assertTrue "plain has no range writes" (not (supportsRangeWrites plain))
expectErr "unsupported range read" BackendError (readRange plain "f" 0L 1)
expectErr "unsupported range write" BackendError (writeRange plain "f" 0L [| 1uy |])
expectErr "unsupported range extension" BackendError (writeRange plain "f" 50L [| 1uy |])
assertEq "empty range read" [||] (expectOk "empty range read" (readRange plain "f" 0L 0))
assertEq "range read at EOF" [||] (expectOk "range read at EOF" (readRange plain "f" 10L 4))
assertEq "empty range write" 0 (expectOk "empty range write" (writeRange plain "f" 0L [||]))
let readOnlyRange =
    expectOk "read hook grant" (issueRootGrant (createProviderWithReadRange fakeStore fakeRead) 1L "" ReadWrite 1000L 100)
assertEq "read hook clamps to size" 3 (expectOk "read hook" (readRange readOnlyRange "f" 7L 100)).Length
expectErr "read hook only: range write" BackendError (writeRange readOnlyRange "f" 0L [| 1uy |])
assertEq "ranges never touch whole-file I/O" 0 wholeCalls
assertEq "unsupported ranges mutate nothing" 0 mutations
assertEq "unsupported ranges skip the quota scan" 0 listCalls

// ============================================================================
// Test 9: Malformed backend results
// ============================================================================
let rangeProvider () = createRangeProvider fakeStore fakeRead fakeWrite fakeTruncate
let ranged = expectOk "range grant" (issueRootGrant (rangeProvider ()) 1L "" ReadWrite 1000L 100)
assertTrue "range provider has range writes" (supportsRangeWrites ranged)
expectErr "range provider has no rename" BackendError (rename ranged "f" "g")
fakeReadLen <- fun n -> n + 1
expectErr "overlong read" BackendError (readRange ranged "f" 0L 4)
fakeReadLen <- fun n -> n - 1
assertEq "short read" 3 (expectOk "short read" (readRange ranged "f" 0L 4)).Length
fakeReadLen <- id
for bad in [ -1; 3; Int32.MaxValue ] do
    fakeWriteCount <- fun _ -> bad
    expectErr (sprintf "write count %d" bad) BackendError (writeRange ranged "f" 0L [| 1uy; 2uy |])
for good in [ 0; 1; 2 ] do
    fakeWriteCount <- fun _ -> good
    assertEq (sprintf "write count %d" good) good
        (expectOk "write count in bounds" (writeRange ranged "f" 0L [| 1uy; 2uy |]))
fakeWriteCount <- id

fakeSize <- -1L
mutations <- 0
rangeReads <- 0
expectErr "negative size stat" BackendError (stat ranged "f")
expectErr "negative size read" BackendError (readRange ranged "f" 0L 1)
expectErr "negative size range write" BackendError (writeRange ranged "f" 0L [| 1uy |])
expectErr "negative size write" BackendError (write ranged "f" [| 1uy |])
expectErr "negative size truncate" BackendError (truncate ranged "f" 0L)
assertEq "negative size reads nothing" 0 rangeReads
fakeSize <- 10L
for kind in [ File; Dir ] do
    fakeEntries <- [| { Name = "x"; Kind = kind; Size = -1L } |]
    expectErr "negative listed size" BackendError (list ranged "")
    expectErr "negative size in quota scan" BackendError (mkdir ranged "new")
for name in [ ""; "."; ".."; "../d"; "a/b"; "a\000b" ] do
    fakeEntries <- [| { Name = name; Kind = Dir; Size = 0L } |]
    listCalls <- 0
    expectErr (sprintf "quota scan rejects directory %A" name) BackendError (mkdir ranged "new")
    assertEq (sprintf "directory %A not traversed" name) 1 listCalls
fakeEntries <- [| { Name = "f"; Kind = File; Size = 10L } |]
assertEq "malformed metadata mutates nothing" 0 mutations

// ============================================================================
// Test 10: Quota scans run only when a bounded dimension grows
// ============================================================================
listCalls <- 0
expectOk "same-size write" (write ranged "f" (fill 10 1uy))
expectOk "shrinking write" (write ranged "f" [||])
assertEq "in-place range write" 2 (expectOk "in-place range write" (writeRange ranged "f" 8L [| 1uy; 2uy |]))
expectOk "shrinking truncate" (truncate ranged "f" 1L)
assertEq "non-growth skips scan" 0 listCalls
let unlimited = expectOk "unlimited grant" (issueRootGrant (rangeProvider ()) 1L "" ReadWrite maxBytes maxEntries)
expectOk "unlimited create" (write unlimited "new" (fill 10 1uy))
expectOk "unlimited mkdir" (mkdir unlimited "new")
expectOk "unlimited extend" (truncate unlimited "f" maxBytes)
assertEq "unlimited skips scan" 0 listCalls
let bounded = expectOk "bounded child" (narrow unlimited 2L "" ReadWrite 20L maxEntries)
expectErr "bounded child is charged" QuotaExceeded (writeRange bounded "f" 20L [| 1uy |])
assertEq "bounded child scanned once" 1 listCalls

// ============================================================================
// Test 11: Revocation inside a preflight callback stops the final operation
// ============================================================================
let durableProvider () =
    createDurableProvider fakeStore fakeMove fakeTruncate fakeRead fakeWrite fakeMove (fun () -> true)
let operations : (string * bool * (Grant -> ScopeResult<unit>)) list =
    let drop result =
        match result with
        | Ok _ -> Ok ()
        | Err e -> Err e
    // The flag marks operations that also run a quota scan.
    [ "readRange", false, fun g -> drop (readRange g "f" 0L 1)
      "write", true, fun g -> write g "new" [| 1uy |]
      "writeRange in place", false, fun g -> drop (writeRange g "f" 0L [| 1uy |])
      "writeRange extend", true, fun g -> drop (writeRange g "f" 10L [| 1uy |])
      "truncate shrink", false, fun g -> truncate g "f" 0L
      "truncate extend", true, fun g -> truncate g "f" 11L
      "mkdir", true, fun g -> mkdir g "new"
      "rename", false, fun g -> rename g "f" "new"
      "renameReplace", false, fun g -> renameReplace g "f" "new"
      "narrow", false, fun g -> drop (narrow g 2L "d" ReadOnly 1L 1) ]
for retiring in [ false; true ] do
    for (name, scans, operation) in operations do
        for inList in (if scans then [ false; true ] else [ false ]) do
            let provider = durableProvider ()
            let grant = expectOk "preflight grant" (issueRootGrant provider 1L "" ReadWrite 1000L 100)
            let kill () = if retiring then retire provider else revoke grant
            if inList then onList <- kill else onStat <- kill
            mutations <- 0
            rangeReads <- 0
            let label = sprintf "%s: %s during %s" name (if retiring then "retire" else "revoke") (if inList then "List" else "Stat")
            expectErr label Revoked (operation grant)
            assertEq (label + " has no effect") 0 (mutations + rangeReads)
            onStat <- ignore
            onList <- ignore

let retiredEarly = durableProvider ()
onStat <- fun () -> retire retiredEarly
expectErr "retire during issuance" Revoked (issueRootGrant retiredEarly 1L "" ReadWrite 1L 1)
onStat <- ignore
let mutable sessionLive = true
let sessionProvider = withLiveness (fun () -> sessionLive) (durableProvider ())
let sessionGrant = expectOk "session grant" (issueRootGrant sessionProvider 1L "" ReadWrite 1000L 100)
onStat <- fun () -> sessionLive <- false
mutations <- 0
expectErr "liveness lost during Stat" Revoked (writeRange sessionGrant "f" 0L [| 1uy |])
assertEq "liveness loss has no effect" 0 mutations
onStat <- ignore

// ============================================================================
// Test 12: Sparse in-memory files beyond 4 GiB
// ============================================================================
let sparse = expectOk "sparse grant" (issueRootGrant (createMemProvider ()) 1L "" ReadWrite maxBytes maxEntries)
let readAt label offset len = expectOk label (readRange sparse "big" offset len)
let sizeOf label = (expectOk label (stat sparse "big")).Size
assertTrue "memory provider has range writes" (supportsRangeWrites sparse)
expectOk "create sparse" (write sparse "big" [| 1uy; 2uy; 3uy |])
// 5 GiB - 3 puts the first bytes at the end of one page and the rest in later ones.
let far = 5L * 1024L * 1024L * 1024L - 3L
let pattern = Array.init 10000 (fun i -> byte (i % 251 + 1))
assertEq "far write" 10000 (expectOk "far write" (writeRange sparse "big" far pattern))
assertEq "far size" (far + 10000L) (sizeOf "far size")
let source = Array.copy pattern
pattern.[0] <- 99uy
assertEq "far read" source (readAt "far read" far 20000)
assertEq "head kept" [| 1uy; 2uy; 3uy; 0uy; 0uy |] (readAt "head kept" 0L 5)
assertEq "hole reads zero" (fill 9000 0uy) (readAt "hole reads zero" 0x100000001L 9000)
assertEq "hole to data" [| 0uy; 0uy; 1uy; 2uy |] (readAt "hole to data" (far - 2L) 4)
(readAt "read is a copy" far 4).[0] <- 77uy
assertEq "stored bytes isolated" 1uy (readAt "stored bytes isolated" far 1).[0]
expectErr "whole read unrepresentable" BackendError (read sparse "big")
// A write between existing pages is inserted in order.
assertEq "middle write" 2 (expectOk "middle write" (writeRange sparse "big" 0x100000000L [| 8uy; 9uy |]))
assertEq "middle read" [| 0uy; 8uy; 9uy; 0uy |] (readAt "middle read" 0xFFFFFFFFL 4)
assertEq "far data unmoved" source (readAt "far data unmoved" far 10000)

// Shrinking inside a page and growing again exposes zeroes, not old bytes.
expectOk "shrink in page" (truncate sparse "big" (far + 5L))
assertEq "shrunk tail" [| 1uy; 2uy; 3uy; 4uy; 5uy |] (readAt "shrunk tail" far 100)
expectOk "extend past old end" (truncate sparse "big" (far + 10000L))
assertEq "re-extended zeroes" (Array.append [| 5uy |] (fill 9995 0uy)) (readAt "re-extended zeroes" (far + 4L) 20000)
expectOk "shrink into hole" (truncate sparse "big" 0x80000000L)
expectOk "extend over dropped pages" (truncate sparse "big" (far + 10000L))
assertEq "dropped middle reads zero" (fill 4 0uy) (readAt "dropped middle" 0xFFFFFFFFL 4)
assertEq "dropped far reads zero" (fill 10000 0uy) (readAt "dropped far" far 10000)

// The largest representable offset, then rename and an ordinary small file.
assertEq "last bytes" 2 (expectOk "last bytes" (writeRange sparse "big" (maxBytes - 2L) [| 6uy; 7uy |]))
assertEq "maximum size" maxBytes (sizeOf "maximum size")
assertEq "read last bytes" [| 0uy; 6uy; 7uy |] (readAt "read last bytes" (maxBytes - 3L) 100)
expectErr "write past maximum" BackendError (writeRange sparse "big" maxBytes [| 1uy |])
expectOk "rename sparse" (rename sparse "big" "moved")
expectOk "replace target" (write sparse "big" [| 4uy |])
expectOk "replace with sparse" (renameReplace sparse "moved" "big")
assertEq "replaced contents" [| 6uy; 7uy |] (readAt "replaced contents" (maxBytes - 2L) 2)
expectOk "shrink to head" (truncate sparse "big" 5L)
assertEq "whole read after shrink" [| 1uy; 2uy; 3uy; 0uy; 0uy |] (expectOk "whole read" (read sparse "big"))
expectOk "truncate to empty" (truncate sparse "big" 0L)
expectOk "extend empty" (truncate sparse "big" 4096L)
assertEq "empty then extended" (fill 4096 0uy) (expectOk "extended read" (read sparse "big"))

printfn "PASS: scoped VFS (%d assertions)" passed

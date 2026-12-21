#load "../os/vfs_scope.fs"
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
    String.replicate 57 "x"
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

// Max segment length = 56 bytes succeeds; 57 already failed above.
let name56 = String.replicate 56 "k"
expectOk "write 56-byte name" (write grantA name56 (bytes "ok"))
expectOk "delete 56-byte name" (delete grantA name56)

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

printfn "PASS: scoped VFS (%d assertions)" passed

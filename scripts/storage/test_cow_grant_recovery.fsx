// Path grants over CowFs volumes which also hold hardlinks made by trusted code.
// Run: dotnet fsi --define:HOST_TEST --exec scripts/storage/test_cow_grant_recovery.fsx
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs"
#load "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs" "cow_fault_device.fsx"
open System.Text
open CowFaultDevice

let ok what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: unexpected %A" what e
let expect what want (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Err e when e = want -> ()
    | VfsScope.Err e -> failwithf "%s: expected %A, got %A" what want e
    | VfsScope.Ok _ -> failwithf "%s: expected %A, got success" what want
let same what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

// ---- Trusted object access. A failure inside a transaction throws out of it. ----
let must what (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: unexpected %A" what e
let atomic volume write (body: CowFs.Tx -> 'a) : 'a = CowFs.atomic volume write (fun tx -> Ok (body tx)) |> must "atomic"
let utf (name: string) = Encoding.Unicode.GetBytes name
let find (tx: CowFs.Tx) (path: string) : CowFs.ObjectInfo =
    let step (dir: CowFs.ObjectInfo) name =
        match CowFs.lookupEntry tx dir.Id (utf name) id |> must path with
        | Some (entry: CowFs.Entry) -> entry.Info
        | None -> failwithf "%s: no entry %s" path name
    path.Split '/' |> Array.fold step (CowFs.info tx CowFs.rootId |> must "root")
let objectAt volume path =
    atomic volume false (fun tx ->
        let info = find tx path
        info, (CowFs.readStream tx info.Id 0L (int info.Length) |> must path : byte[]))
let namesIn volume path =
    atomic volume false (fun tx -> CowFs.entries tx (find tx path).Id |> must path)
    |> Array.map (fun (e: CowFs.Entry) -> Encoding.Unicode.GetString e.Name) |> Array.sort
let unlinkName volume dir name =
    atomic volume true (fun tx -> CowFs.unlinkEntry tx (find tx dir).Id (utf name) id |> must "unlink")

// ---- Fixture: private/secret, later linked as public/alias, and a plain file in each ----
let secret = Array.init 9000 (fun i -> byte (1 + (i * 31 + i / 256 * 7) % 255))
let plain = Encoding.ASCII.GetBytes "plain"
let cloneName = Encoding.ASCII.GetBytes "work"
let blank () = new Disk(Array.zeroCreate<byte> (1024 * 4096), true)
let mount (disk: Disk) = CowFs.openVolume disk.Device |> ok "mount"
let issue volume dir = VfsScope.issueRootGrant (CowFs.provider volume) 7L dir VfsScope.ReadWrite 1000000L 100 |> ok "grant"
let grants volume = [ issue volume "public", "alias"; issue volume "private", "secret" ]
let populate (disk: Disk) =
    let volume = CowFs.format disk.Device |> ok "format"
    let root = issue volume ""
    for dir in [ "private"; "public" ] do
        VfsScope.mkdir root dir |> ok "mkdir"
        VfsScope.write root (dir + "/open") plain |> ok "write plain"
    VfsScope.write root "private/secret" secret |> ok "write secret"
    volume
let link volume =
    atomic volume true (fun tx ->
        let file = find tx "private/secret"
        CowFs.linkObject tx file.Id (find tx "public").Id (utf "alias") id false |> must "link"
        file.Id)

/// Every path operation on either name is denied, and none has an effect.
let refuses what volume fileId (held: (VfsScope.Grant * string) list) =
    let opens () = [ for dir in [ "private"; "public" ] -> objectAt volume (dir + "/open") ]
    let before = opens ()
    for grant, name in held do
        let denied op result = expect (sprintf "%s: %s %s" what op name) VfsScope.Denied result
        denied "stat" (VfsScope.stat grant name)
        denied "list directory of" (VfsScope.list grant "")
        denied "read" (VfsScope.read grant name)
        denied "range read" (VfsScope.readRange grant name 0L 1)
        denied "write" (VfsScope.write grant name plain)
        denied "range write" (VfsScope.writeRange grant name 0L plain)
        for size in [ 0L; 9001L ] do denied "truncate" (VfsScope.truncate grant name size)
        denied "delete" (VfsScope.delete grant name)
        denied "narrow to" (VfsScope.narrow grant 8L name VfsScope.ReadOnly 1L 1)
        for move in [ VfsScope.rename; VfsScope.renameReplace ] do
            for target in [ "moved"; "open" ] do denied "move away" (move grant name target)
            denied "move onto" (move grant "open" name)
    let info : CowFs.ObjectInfo = { Id = fileId; Directory = false; Links = 2; Length = 9000L }
    for path in [ "private/secret"; "public/alias" ] do same (what + ": " + path) (info, secret) (objectAt volume path)
    same (what + ": names") ([| "open"; "secret" |], [| "alias"; "open" |]) (namesIn volume "private", namesIn volume "public")
    same (what + ": plain files") before (opens ())

let aliases () =
    use disk = blank ()
    let volume = populate disk
    let held = grants volume
    let pub, priv = fst held.[0], fst held.[1]
    same "read before link" secret (VfsScope.read priv "secret" |> ok "read before link")
    expect "public cannot name the secret" VfsScope.NotFound (VfsScope.read pub "secret")
    VfsScope.write pub "scratch" plain |> ok "create before link"
    VfsScope.delete pub "scratch" |> ok "delete before link"
    let fileId = link volume
    refuses "grants older than the link" volume fileId held
    same "plain file stays readable" plain (VfsScope.read pub "open" |> ok "read plain")
    use again = new Disk(disk.Image(), true)
    let volume = mount again
    let held = grants volume
    refuses "remount" volume fileId held
    let copy = CowFs.clone volume cloneName |> ok "clone"
    refuses "clone" copy fileId (grants copy)
    // Unlinking either name leaves an ordinary file, in that root only.
    unlinkName copy "private" "secret"
    same "last name in clone" secret (VfsScope.read (issue copy "public") "alias" |> ok "read last name")
    refuses "primary after clone unlink" volume fileId held
    unlinkName volume "public" "alias"
    expect "unlinked alias" VfsScope.NotFound (VfsScope.stat (fst held.[0]) "alias")
    same "read after unlink" secret (VfsScope.read (fst held.[1]) "secret" |> ok "read after unlink")
    VfsScope.write (fst held.[1]) "secret" plain |> ok "write after unlink"
    let info, data = objectAt volume "private/secret"
    same "object after unlink" (fileId, 1, plain) (info.Id, info.Links, data)
    same "clone keeps old bytes" secret (snd (objectAt copy "public/alias"))

let quotas () =
    use disk = blank ()
    let root = issue (CowFs.format disk.Device |> ok "format") ""
    VfsScope.mkdir root "box" |> ok "box"
    let box = VfsScope.narrow root 1L "box" VfsScope.ReadWrite 100L 5 |> ok "box grant"
    for dir in [ "a"; "b" ] do VfsScope.mkdir box dir |> ok dir
    let child dir entries = VfsScope.narrow box 2L dir VfsScope.ReadWrite 60L entries |> ok "child"
    let a, b, tight = child "a" 3, child "b" 3, child "a" 1
    VfsScope.write a "f" (Array.create 50 1uy) |> ok "a/f"
    // The ancestor still has room here, so only the child's own quota can refuse.
    expect "child bytes" VfsScope.QuotaExceeded (VfsScope.writeRange a "f" 50L (Array.create 11 2uy))
    expect "child entries" VfsScope.EntryLimitExceeded (VfsScope.mkdir tight "d")
    VfsScope.write b "f" (Array.create 45 3uy) |> ok "b/f"
    // Now the child has room, but its sibling has used up the ancestor's.
    expect "ancestor bytes" VfsScope.QuotaExceeded (VfsScope.truncate a "f" 56L)
    same "exact byte limit" 5 (VfsScope.writeRange a "f" 50L (Array.create 5 2uy) |> ok "exact byte limit")
    VfsScope.mkdir a "d" |> ok "exact entry limit"
    expect "ancestor entries" VfsScope.EntryLimitExceeded (VfsScope.mkdir b "d")
    VfsScope.delete a "f" |> ok "free"
    VfsScope.mkdir b "d" |> ok "freed entry"
    let grand = VfsScope.narrow a 3L "d" VfsScope.ReadWrite 10L 1 |> ok "grandchild"
    VfsScope.revoke a
    for grant in [ a; grand ] do
        expect "revoked list" VfsScope.Revoked (VfsScope.list grant "")
        expect "revoked write" VfsScope.Revoked (VfsScope.write grant "x" [||])
        expect "revoked narrow" VfsScope.Revoked (VfsScope.narrow grant 4L "" VfsScope.ReadOnly 0L 0)
    for grant in [ box; b; tight ] do VfsScope.list grant "" |> ok "unrevoked relative" |> ignore

let lifetimes () =
    use disk = blank ()
    let volume = populate disk
    let stale what view grant =
        expect (what + " read") VfsScope.Revoked (VfsScope.read grant "open")
        expect (what + " write") VfsScope.Revoked (VfsScope.write grant "open" secret)
        for write in [ false; true ] do
            same (what + " atomic") (Error VfsScope.Revoked) (CowFs.atomic view write (fun tx -> CowFs.info tx CowFs.rootId))
    let old = CowFs.clone volume cloneName |> ok "clone"
    let oldGrant = issue old "public"
    VfsScope.write oldGrant "open" secret |> ok "diverge"
    CowFs.dropRoot volume cloneName |> ok "drop"
    stale "dropped" old oldGrant
    let next = CowFs.clone volume cloneName |> ok "recreate"
    stale "recreated" old oldGrant
    let grant, nextGrant = issue volume "public", issue next "public"
    for current in [ grant; nextGrant ] do same "current root" plain (VfsScope.read current "open" |> ok "current root")
    disk.Live <- false
    stale "device, primary" volume grant
    stale "device, clone" next nextGrant
    use again = new Disk(disk.Image(), true)
    same "after device revocation" plain (snd (objectAt (mount again) "public/open"))

let cloneFaults () =
    use disk = blank ()
    let fileId = link (populate disk)
    let sawOld, sawNew = ref false, ref false
    let prepare (disk: Disk) =
        let volume = mount disk
        fun () ->
            match CowFs.clone volume cloneName with
            | VfsScope.Ok _ -> true
            | VfsScope.Err VfsScope.BackendError -> false
            | VfsScope.Err e -> failwithf "faulted clone: unexpected %A" e
    let check completed (disk: Disk) =
        let volume = mount disk
        refuses "recovered primary" volume fileId (grants volume)
        let copy =
            match CowFs.listRoots volume |> ok "list roots" with
            | [||] when not completed ->
                sawOld.Value <- true
                CowFs.clone volume cloneName |> ok "retry clone"
            | [| name, true |] when name = cloneName ->
                if not completed then sawNew.Value <- true
                CowFs.openRoot volume cloneName |> ok "open clone"
            | roots -> failwithf "completed=%b: unexpected roots %A" completed roots
        expect "duplicate clone" VfsScope.AlreadyExists (CowFs.clone volume cloneName)
        refuses "recovered clone" copy fileId (grants copy)
        // Same length: growth would have to measure a directory it may not list.
        VfsScope.write (issue copy "public") "open" (Array.rev plain) |> ok "write in clone"
        same "clone edit" (Array.rev plain) (snd (objectAt copy "public/open"))
        same "primary unaffected" plain (snd (objectAt volume "public/open"))
    sweep "clone" (disk.Image()) prepare check
    same "faults left both outcomes" (true, true) (sawOld.Value, sawNew.Value)

for name, test in [ "aliases", aliases; "quotas", quotas; "lifetimes", lifetimes; "clone faults", cloneFaults ] do
    test ()
    printfn "ok %s" name
printfn "CowFs grants: PASS"

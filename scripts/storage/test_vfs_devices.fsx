// Two CowFs volumes on disjoint views of one block device, composed by VfsMount,
// with a JFS2 volume on a device of its own grafted beneath them.
// Run: dotnet fsi --exec scripts/storage/test_vfs_devices.fsx
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/SparseRam.fs" "../../lib/storage/BlockGeom.fs"
#load "../../lib/storage/VfsScope.fs" "../../lib/storage/Jfs2.fs" "../../lib/storage/VfsMount.fs"
#load "../../lib/storage/block_tree.fs" "../../lib/storage/CowFs.fs"

// VfsScope and BlockClient stay qualified: both define Revoked and Denied, and
// VfsScope.Ok would shadow the Result.Ok that devices return.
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

let succeed what (result: Result<'a, 'e>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: unexpected %A" what e

/// Never zero, so neither a hole nor an untouched block can pass for data.
let pattern seed n = Array.init n (fun i -> byte (1 + (i * 31 + i / 256 * 7 + seed) % 255))

// ---- One device: a volatile cache in front of durable bytes ----

let page = 4096
let capacity = 300L
let durable = Array.zeroCreate<byte> (int capacity * page)
let cache = Array.zeroCreate<byte> durable.Length
let mutable live = true
let mutable transfers = 0

let transfer index (data: byte[]) (copy: int -> unit) : Result<unit, BlockClient.BlockError> =
    transfers <- transfers + 1
    if not live then Error BlockClient.Revoked
    elif data.Length <> page then Error BlockClient.InvalidArg
    elif index < 0L || index >= capacity then Error BlockClient.OutOfBounds
    else Ok (copy (int index * page))

let disk : BlockClient.Device =
    { Capacity = capacity
      BlockSize = page
      Writable = true
      IsLive = fun () -> live
      Read = fun index dst -> transfer index dst (fun at -> Array.blit cache at dst 0 page)
      Write = fun index src -> transfer index src (fun at -> Array.blit src 0 cache at page)
      Flush = fun () ->
        transfers <- transfers + 1
        if live then Ok (Array.blit cache 0 durable 0 cache.Length) else Error BlockClient.Revoked }

let powerLoss () = Array.blit durable 0 cache 0 cache.Length
let blank first count = Array.forall ((=) 0uy) (Array.sub cache (first * page) (count * page))

// Blocks 0-99 hold the root volume. The other volume starts in the eight blocks
// at 200 and continues at 100-191. Nothing may touch the remaining blocks.
let slice start count = BlockGeom.slice disk start count |> succeed "slice"
let rootDevice = slice 0L 100L
let subDevice = BlockGeom.concat [| slice 200L 8L; slice 100L 92L |] |> succeed "concat"

// ---- Composition ----

let gib = 1L <<< 30
let rw = VfsScope.ReadWrite

/// Grant only `subdir` of a provider, by narrowing a grant on all of it.
let grantOf provider holder subdir quota =
    let whole = VfsScope.issueRootGrant provider holder "" rw quota 100 |> ok "root grant"
    VfsScope.narrow whole holder subdir rw quota 100 |> ok "narrow"

/// The home directory of the root volume, with the other volume's export at mnt.
let compose rootVolume subVolume =
    let home = grantOf (CowFs.provider rootVolume) 1L "home" gib
    let export = grantOf (CowFs.provider subVolume) 2L "export" (8L * gib)
    let provider = VfsMount.mount home "mnt" export |> ok "mount"
    home, provider, VfsScope.issueRootGrant provider 3L "" rw (8L * gib) 100 |> ok "composed grant"

let names grant path =
    VfsScope.list grant path |> ok ("list " + path)
    |> Array.map (fun (e: VfsScope.DirEntry) -> e.Name)
    |> Array.sort
let read grant path = VfsScope.read grant path |> ok ("read " + path)
let sizeOf grant path =
    let stat : VfsScope.Stat = VfsScope.stat grant path |> ok ("stat " + path)
    stat.Size

let expectRevoked what grant dir file =
    let revoked operation result = expect (what + " " + operation) VfsScope.Revoked result
    same (what + " liveness") false (VfsScope.isLive grant)
    revoked "stat" (VfsScope.stat grant file)
    revoked "list" (VfsScope.list grant dir)
    revoked "range read" (VfsScope.readRange grant file 0L 1)
    revoked "range write" (VfsScope.writeRange grant file 0L [| 1uy |])
    revoked "flush" (VfsScope.flush grant)

let rootVolume = CowFs.format rootDevice |> ok "format root"
let subVolume = CowFs.format subDevice |> ok "format subtree"
let put volume (path: string) data = CowFs.writeFile volume (path.Split '/') data |> ok ("put " + path)
let mkdir volume (path: string) = CowFs.mkdir volume (path.Split '/') |> ok ("mkdir " + path)

let secret, own, hidden, note = pattern 1 50, pattern 2 60, pattern 3 70, pattern 4 40000
mkdir rootVolume "home"
mkdir rootVolume "home/mnt"
put rootVolume "secret" secret
put rootVolume "home/own" own
put rootVolume "home/mnt/hidden" hidden
mkdir subVolume "export"
mkdir subVolume "export/inner"
put subVolume "secret" secret

let home, _, composed = compose rootVolume subVolume

// ---- Isolation ----

same "composed root" [| "mnt"; "own" |] (names composed "")
same "graft hides the directory" [| "inner" |] (names composed "mnt")
expect "hidden file" VfsScope.NotFound (VfsScope.stat composed "mnt/hidden")
same "hidden file in its own volume" hidden (read home "mnt/hidden")

// The same relative name reaches a different volume on each side.
VfsScope.write composed "mnt/own" note |> ok "write graft"
same "root file" own (read composed "own")
same "graft file" note (read composed "mnt/own")
same "graft file in its volume" note (CowFs.readFile subVolume [| "export"; "own" |] |> ok "direct read")
expect "move across the mount" VfsScope.Denied (VfsScope.rename composed "own" "mnt/moved")

// ---- Bounded range I/O beyond 4 GiB ----

let offset = 4L * gib + int64 page - 100L
let data = pattern 5 5000
let finish = offset + int64 data.Length
let nested = VfsScope.narrow composed 4L "mnt/inner" rw finish 10 |> ok "narrow through mount"

for path in [ "secret"; "own"; "mnt" ] do
    expect ("outside name " + path) VfsScope.NotFound (VfsScope.stat nested path)
for grant in [ home; composed; nested ] do
    for path in [ ".."; "../secret"; "mnt/../../secret"; "/secret" ] do
        expect ("escape " + path) VfsScope.InvalidPath (VfsScope.stat grant path)

let checkBig what grant path =
    same (what + " size") finish (sizeOf grant path)
    let expected = Array.append (Array.zeroCreate 16) data
    same (what + " data, clamped at EOF") expected
        (VfsScope.readRange grant path (offset - 16L) (expected.Length + 100) |> ok what)
    same (what + " across the page") (Array.sub data 90 20)
        (VfsScope.readRange grant path (offset + 90L) 20 |> ok what)

VfsScope.write nested "big" [||] |> ok "create big"
same "range write count" data.Length (VfsScope.writeRange nested "big" offset data |> ok "range write")
expect "write past the quota" VfsScope.QuotaExceeded (VfsScope.writeRange nested "big" finish [| 1uy |])
checkBig "nested" nested "big"
checkBig "composed" composed "mnt/inner/big"

// ---- Durability and stale grants ----

VfsScope.flush nested |> ok "flush"
CowFs.close subVolume
expectRevoked "composition without its subtree" composed "mnt" "own"
same "root volume alone" own (read home "own")
CowFs.close rootVolume
powerLoss ()

let rootAgain = CowFs.openVolume rootDevice |> ok "reopen root"
let subAgain = CowFs.openVolume subDevice |> ok "reopen subtree"
expectRevoked "old root grant" home "" "own"
expectRevoked "old composed grant" composed "mnt" "own"
expectRevoked "old nested grant" nested "" "big"

let home2, provider2, composed2 = compose rootAgain subAgain
same "surviving root" [| "mnt"; "own" |] (names composed2 "")
same "surviving graft" [| "inner"; "own" |] (names composed2 "mnt")
same "surviving root file" own (read composed2 "own")
same "surviving graft file" note (read composed2 "mnt/own")
same "surviving hidden file" hidden (read home2 "mnt/hidden")
checkBig "surviving" composed2 "mnt/inner/big"

same "both concat parts are used" (false, false) (blank 200 8, blank 100 92)
same "blocks outside the views are untouched" (true, true) (blank 192 8, blank 208 92)

// ---- Another file system beneath the composition ----

/// Graft one directory of a JFS2 volume inside the CowFs graft of `cow`. Both
/// CowFs volumes stay live throughout, and must outlast the JFS2 device.
let checkJfs2Graft cow =
    let device, release =
        match SparseRam.create 4096L 512 with
        | Some store -> store
        | None -> failwith "JFS2 device: no memory"
    let openJfs2 what = Jfs2.openVolume device Jfs2.anyRoom |> succeed what

    /// The exported directory, and it mounted in the CowFs namespace.
    let graft volume =
        let share = grantOf (Jfs2.provider volume) 6L "share" 65536L
        let provider = VfsMount.mount cow "mnt/jfs" share |> ok "mount JFS2"
        share, VfsScope.issueRootGrant provider 7L "" rw (8L * gib) 100 |> ok "grant over JFS2"

    /// Read the file by object id, bypassing the scopes and mounts.
    let readDirect volume length =
        let id =
            [ "share"B; "inner"B; "note"B ]
            |> List.fold (fun dir name -> Jfs2.lookup volume dir name |> succeed "JFS2 lookup") Jfs2.RootId
        let stat : Jfs2.Stat = Jfs2.stat volume id |> succeed "JFS2 stat"
        same "direct JFS2 size" (int64 length) stat.Size
        let bytes = Array.zeroCreate<byte> length
        same "direct JFS2 count" (int64 length)
            (Jfs2.read volume id 0L (int64 length) (Jfs2.toArray bytes) |> succeed "JFS2 read")
        bytes

    // CowFs must keep only what it held at the mount point, and its own files.
    let checkCow what =
        same (what + ": CowFs mount point") [| "shadow" |] (names cow "mnt/jfs")
        expect (what + ": JFS2 file in CowFs") VfsScope.NotFound (VfsScope.stat cow "mnt/jfs/inner/note")
        same (what + ": CowFs root file") own (read cow "own")
        same (what + ": CowFs graft file") note (read cow "mnt/own")

    VfsScope.mkdir cow "mnt/jfs" |> ok "mkdir JFS2 mount point"
    VfsScope.write cow "mnt/jfs/shadow" hidden |> ok "write shadowed file"

    Jfs2.format device |> succeed "format JFS2"
    let volume = openJfs2 "open JFS2"
    Jfs2.create volume Jfs2.RootId "share"B Jfs2.DirectoryKind |> succeed "create share" |> ignore
    Jfs2.create volume Jfs2.RootId "private"B Jfs2.FileKind |> succeed "create private" |> ignore

    let share, outer = graft volume
    same "JFS2 graft hides the directory" [||] (names outer "mnt/jfs")
    expect "JFS2 file outside the share" VfsScope.NotFound (VfsScope.stat outer "mnt/jfs/private")
    expect "escape from the share" VfsScope.InvalidPath (VfsScope.stat outer "mnt/jfs/../private")
    expect "move from CowFs to JFS2" VfsScope.Denied (VfsScope.rename outer "mnt/own" "mnt/jfs/moved")

    // A range that starts past a hole and crosses sectors, written both through
    // the whole namespace and through a grant narrowed to a directory in JFS2.
    let start, part = 700, pattern 6 1000
    let expected = Array.append (Array.zeroCreate start) part
    let half = part.Length / 2
    VfsScope.mkdir outer "mnt/jfs/inner" |> ok "mkdir in JFS2"
    VfsScope.write outer "mnt/jfs/inner/note" [||] |> ok "create in JFS2"
    let inner = VfsScope.narrow outer 8L "mnt/jfs/inner" rw (int64 expected.Length) 1 |> ok "narrow into JFS2"
    same "JFS2 write by mounted path" half
        (VfsScope.writeRange outer "mnt/jfs/inner/note" (int64 start) (Array.sub part 0 half) |> ok "write JFS2")
    same "JFS2 write by nested grant" (part.Length - half)
        (VfsScope.writeRange inner "note" (int64 (start + half)) (Array.sub part half (part.Length - half))
         |> ok "write JFS2 nested")
    expect "JFS2 write past the nested quota" VfsScope.QuotaExceeded
        (VfsScope.writeRange inner "note" (int64 expected.Length) [| 1uy |])
    same "JFS2 range by mounted path" part
        (VfsScope.readRange outer "mnt/jfs/inner/note" (int64 start) part.Length |> ok "read JFS2 range")
    same "JFS2 file by nested grant" expected (read inner "note")
    same "JFS2 file read directly" expected (readDirect volume expected.Length)
    checkCow "JFS2 mounted"

    VfsScope.flush outer |> ok "flush across file systems"
    Jfs2.close volume

    let expectOldRevoked what =
        expectRevoked (what + ", share") share "" "inner/note"
        expectRevoked (what + ", namespace") outer "mnt/jfs" "mnt/jfs/inner/note"
        expectRevoked (what + ", nested") inner "" "note"
    expectOldRevoked "JFS2 closed"
    checkCow "JFS2 closed"

    let again = openJfs2 "reopen JFS2"
    expectOldRevoked "JFS2 reopened"
    same "surviving JFS2 file read directly" expected (readDirect again expected.Length)
    let share2, outer2 = graft again
    same "surviving JFS2 file" expected (read outer2 "mnt/jfs/inner/note")

    // The volume is still open here: losing its device alone must revoke it.
    release ()
    same "JFS2 device liveness" false (device.IsLive ())
    expectRevoked "share on a released device" share2 "" "inner/note"
    expectRevoked "namespace on a released device" outer2 "mnt/jfs" "mnt/jfs/inner/note"
    checkCow "JFS2 released"
    Jfs2.close again

checkJfs2Graft composed2

// ---- Device revocation ----

live <- false
transfers <- 0
same "view liveness" (false, false) (rootDevice.IsLive (), subDevice.IsLive ())
expectRevoked "root grant on a dead device" home2 "" "own"
expectRevoked "composed root on a dead device" composed2 "" "own"
expectRevoked "graft on a dead device" composed2 "mnt" "mnt/inner/big"
expect "new grant" VfsScope.Revoked (VfsScope.issueRootGrant provider2 5L "" rw 0L 0)
expect "reopen" VfsScope.Revoked (CowFs.openVolume subDevice)
same "transfers after revocation" 0 transfers

printfn "PASS: CowFs volumes on sliced and joined devices, composed by VfsMount with JFS2"

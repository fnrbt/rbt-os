#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../os/vfs_scope.fs"
#load "../os/block_lease.fs"
#load "../os/block_pool.fs"
#load "../os/packages.fs"

open System
open System.IO
open System.Text
open System.Runtime.InteropServices
open Packages

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

let expectOk (name: string) (r: PackageResult<'T>) : 'T =
    match r with
    | Ok v ->
        passed <- passed + 1
        v
    | Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Err %A" name e

let expectErr (name: string) (want: PackageError) (r: PackageResult<'T>) =
    match r with
    | Err e when e = want ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected Err %A, got %A" name want other

let expectVfsOk (name: string) (r: VfsScope.ScopeResult<'T>) : 'T =
    match r with
    | VfsScope.Ok v ->
        passed <- passed + 1
        v
    | VfsScope.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected VfsScope.Ok, got Err %A" name e

let expectVfsErr (name: string) (want: VfsScope.ScopeError) (r: VfsScope.ScopeResult<'T>) =
    match r with
    | VfsScope.Err e when e = want ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected VfsScope.Err %A, got %A" name want other

let utf8 (s: string) = Encoding.UTF8.GetBytes s

let makePattern (seed: byte) (len: int) : byte[] =
    let b = Array.zeroCreate<byte> len
    for i = 0 to len - 1 do
        b.[i] <- byte ((int seed * 41 + i * 17 + (i >>> 8) * 13) &&& 0xFF)
    b

// Inspectable RAM backend so we can flip a byte and test corruption detection.
type InspectableBackend(totalBlocks: int) =
    let blocks = Array.init totalBlocks (fun _ -> Array.zeroCreate<byte> BlockLease.BlockSize)
    member _.Blocks = blocks
    member _.Backend : BlockLease.BlockBackend =
        { TotalBlocks = int64 totalBlocks
          ReadBlock = fun blk dst dstOff ->
              if blk < 0L || blk >= int64 totalBlocks || dstOff < 0 || dstOff > dst.Length - BlockLease.BlockSize then
                  false
              else
                  Array.blit blocks.[int blk] 0 dst dstOff BlockLease.BlockSize
                  true
          WriteBlock = fun blk src srcOff ->
              if blk < 0L || blk >= int64 totalBlocks || srcOff < 0 || srcOff > src.Length - BlockLease.BlockSize then
                  false
              else
                  Array.blit src srcOff blocks.[int blk] 0 BlockLease.BlockSize
                  true
          Flush = fun () -> true }

// ---- Synthetic RBTAOTM1 v2 builder (matching scripts/test_managed_link.fsx) ----
type SymSpec =
    { Name: string; Section: string; Offset: int; Size: int; Export: bool; Align: int }
type TextRelocSpec =
    { Ins: int; Form: byte; Pos: int; Kind: byte; Symbol: string; Addend: int64 }
type DataRelocSpec =
    { Off: int; Symbol: string; Addend: int64 }
type GcFuncSpec =
    { Pc: int; Len: int; Frame: int; Safepoints: int[]; Name: string }

let private wrStr (bw: BinaryWriter) (s: string) =
    let bytes = Encoding.UTF8.GetBytes s
    bw.Write(int32 bytes.Length)
    bw.Write(bytes)

let private buildGcTable (funcs: GcFuncSpec[]) =
    if funcs.Length = 0 then [||]
    else
        use ms = new MemoryStream()
        use bw = new BinaryWriter(ms)
        let namesMs = new MemoryStream()
        let keyOffs = Array.zeroCreate<int> funcs.Length
        let keyLens = Array.zeroCreate<int> funcs.Length
        let mutable totalPoints = 0
        for i = 0 to funcs.Length - 1 do
            let nb = Encoding.UTF8.GetBytes funcs.[i].Name
            keyOffs.[i] <- int namesMs.Position
            keyLens.[i] <- nb.Length
            namesMs.Write(nb, 0, nb.Length)
            totalPoints <- totalPoints + funcs.[i].Safepoints.Length
        let namesBytes = namesMs.ToArray()
        bw.Write(0x47544252)
        bw.Write(0x31425443)
        bw.Write(1)
        bw.Write(funcs.Length)
        bw.Write(totalPoints)
        bw.Write(0)
        bw.Write(namesBytes.Length)
        let mutable nextPt = 0
        for i = 0 to funcs.Length - 1 do
            let f = funcs.[i]
            bw.Write(f.Pc)
            bw.Write(f.Len)
            bw.Write(f.Frame)
            bw.Write(nextPt)
            bw.Write(f.Safepoints.Length)
            bw.Write(keyOffs.[i])
            bw.Write(keyLens.[i])
            nextPt <- nextPt + f.Safepoints.Length
        for f in funcs do
            for sp in f.Safepoints do
                bw.Write(sp)
                bw.Write(f.Frame)
                bw.Write(0)
                bw.Write(0)
                bw.Write(0)
                bw.Write(0)
                bw.Write(0)
        bw.Write(namesBytes)
        ms.ToArray()

let private buildRbo
    (text: byte[]) (textAlign: int)
    (rodata: byte[]) (roAlign: int)
    (dataLen: int) (dataAlign: int)
    (syms: SymSpec[])
    (textRelocs: TextRelocSpec[])
    (dataRelocs: DataRelocSpec[])
    (gcFuncs: GcFuncSpec[]) =
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms)
    bw.Write(0x41544252)
    bw.Write(0x314D544F)
    bw.Write(2)
    bw.Write(0)
    bw.Write(3)
    wrStr bw ".text";   bw.Write(textAlign); bw.Write(text.Length);   bw.Write(text)
    wrStr bw ".rodata"; bw.Write(roAlign);   bw.Write(rodata.Length); bw.Write(rodata)
    wrStr bw ".data";   bw.Write(dataAlign); bw.Write(dataLen);       bw.Write(Array.zeroCreate<byte> dataLen)
    bw.Write(syms.Length)
    for s in syms do
        wrStr bw s.Name; wrStr bw s.Section; bw.Write(s.Offset); bw.Write(s.Size)
        bw.Write(if s.Export then 1uy else 0uy); bw.Write(s.Align)
    bw.Write(textRelocs.Length)
    for r in textRelocs do
        bw.Write(r.Ins); bw.Write(r.Form); bw.Write(r.Pos); bw.Write(r.Kind)
        wrStr bw r.Symbol; bw.Write(r.Addend)
    bw.Write(dataRelocs.Length)
    for r in dataRelocs do
        wrStr bw ".data"; bw.Write(r.Off); wrStr bw r.Symbol; bw.Write(r.Addend)
    let gc = buildGcTable gcFuncs
    bw.Write(gc.Length)
    bw.Write(gc)
    ms.ToArray()

let private makeGuest alias textLen litPayloadLen roAlign slots extraSyms textRelocs safepoints litFill =
    let text = Array.init textLen (fun i -> byte ((i * 7 + 3) &&& 0xFF))
    let rodata = Array.zeroCreate<byte> (8 + litPayloadLen)
    rodata.[0] <- byte (litPayloadLen &&& 0xFF)
    rodata.[1] <- byte ((litPayloadLen >>> 8) &&& 0xFF)
    for i = 0 to litPayloadLen - 1 do rodata.[8 + i] <- byte ((int litFill + i) &&& 0xFF)
    let dataLen = 8 + slots * 8
    let baseSyms =
        [| { Name = "<main>"; Section = ".text"; Offset = 0; Size = min 16 textLen; Export = true; Align = 1 }
           { Name = alias; Section = ".text"; Offset = 0; Size = min 16 textLen; Export = true; Align = 1 }
           { Name = "__rbt_heap_literals"; Section = ".rodata"; Offset = 8; Size = litPayloadLen; Export = false; Align = 1 }
           { Name = "__rbt_functable"; Section = ".data"; Offset = 0; Size = slots * 8; Export = false; Align = 1 } |]
    let fnSyms =
        Array.init slots (fun k ->
            let off = min (textLen - 1) (k * 4)
            { Name = sprintf "fn_%d" k; Section = ".text"; Offset = off; Size = 1; Export = false; Align = 1 })
    let syms = Array.concat [| baseSyms; fnSyms; extraSyms |]
    let dataRelocs = Array.init slots (fun k -> { Off = k * 8; Symbol = sprintf "fn_%d" k; Addend = 0L })
    let gcFuncs = [| { Pc = 0; Len = textLen; Frame = 16; Safepoints = safepoints; Name = "<main>" } |]
    buildRbo text 16 rodata roAlign dataLen 8 syms textRelocs dataRelocs gcFuncs

let private makeStubs () =
    buildRbo (Array.create 16 0x90uy) 16 [||] 1 0 1
        [| { Name = "rt_closure_entry"; Section = ".text"; Offset = 0; Size = 8; Export = true; Align = 1 } |]
        [||] [||] [||]

let private makeRuntime () =
    buildRbo (Array.create 16 0xC3uy) 16 [||] 1 0 1
        [| { Name = "gc_collect"; Section = ".text"; Offset = 0; Size = 8; Export = true; Align = 1 } |]
        [||] [||] [||]

// ============================================================================
printfn "=== 1. FIPS 180-4 SHA-256 known vectors ==="
checkEq "sha256 empty" (sha256Hex [||]) "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
checkEq "sha256 abc" (sha256Hex (utf8 "abc")) "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
checkEq "sha256 448-bit" (sha256Hex (utf8 "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq"))
    "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"

// ============================================================================
printfn "=== 2. mountStore refuses blank disk + createStore/stage/commit ==="
let blankDisk = BlockLease.createRamBackend 64
match mountStore blankDisk with
| Err _ -> passed <- passed + 1
| Ok _ ->
    failed <- failed + 1
    eprintfn "FAIL: mountStore must reject blank backend"

let disk = InspectableBackend 128
let store = expectOk "createStore" (createStore disk.Backend 16)

// Invalid names & versions
expectErr "invalid pkg name empty" InvalidName (beginStage store "" "1.0.0" TrustedManagedRbo [||] [||])
expectErr "invalid pkg name slash" InvalidName (beginStage store "a/b" "1.0.0" TrustedManagedRbo [||] [||])
expectErr "invalid pkg name dotdot" InvalidName (beginStage store ".." "1.0.0" TrustedManagedRbo [||] [||])
expectErr "invalid version empty" InvalidName (beginStage store "pkg" "" TrustedManagedRbo [||] [||])
expectErr "invalid version slash" InvalidName (beginStage store "pkg" "1/0" TrustedManagedRbo [||] [||])
expectErr "invalid entrypoint abs" InvalidAsset (beginStage store "pkg" "1.0.0" TrustedManagedRbo [||] [| "/bin/app" |])
expectErr "invalid entrypoint dup" InvalidAsset (beginStage store "pkg" "1.0.0" TrustedManagedRbo [||] [| "a"; "a" |])

// Stage with invalid asset paths & duplicate asset
let stBad = expectOk "beginStage bad" (beginStage store "alpha" "1.0.0" TrustedManagedRbo [||] [| "bin/app.rbo" |])
expectErr "empty path" InvalidAsset (addAsset stBad "" (utf8 "x"))
expectErr "leading slash" InvalidAsset (addAsset stBad "/etc/passwd" (utf8 "x"))
expectErr "trailing slash" InvalidAsset (addAsset stBad "bin/" (utf8 "x"))
expectErr "double slash" InvalidAsset (addAsset stBad "bin//app" (utf8 "x"))
expectErr "dot segment" InvalidAsset (addAsset stBad "./app" (utf8 "x"))
expectErr "dotdot segment" InvalidAsset (addAsset stBad "bin/../app" (utf8 "x"))
expectErr "backslash" InvalidAsset (addAsset stBad "bin\\app" (utf8 "x"))
expectErr "NUL char" InvalidAsset (addAsset stBad "bin/a\u0000b" (utf8 "x"))
expectErr "control char" InvalidAsset (addAsset stBad "bin/a\tb" (utf8 "x"))
expectErr "DEL char" InvalidAsset (addAsset stBad "bin/a\u007fb" (utf8 "x"))
expectErr "segment too long" InvalidAsset (addAsset stBad (String('x', 57)) (utf8 "x"))
let deepPath = String.concat "/" (Array.create 33 "d")
expectErr "depth too long" InvalidAsset (addAsset stBad deepPath (utf8 "x"))

// Missing declared entrypoint asset fails commitStage
expectErr "missing entrypoint" InvalidAsset (commitStage stBad)

let dataA = makePattern 0x11uy 300
let dataB = makePattern 0x22uy 5000 // multi-block asset
ignore (expectOk "addAsset bin/app.rbo" (addAsset stBad "bin/app.rbo" dataA))
expectErr "duplicate asset path" AlreadyExists (addAsset stBad "bin/app.rbo" dataB)
ignore (expectOk "addAsset assets/ui/logo.bin" (addAsset stBad "assets/ui/logo.bin" dataB))

// Mutating caller buffer after addAsset must not alter committed contents
let mutableAssetBuf = utf8 "immutable-payload"
ignore (expectOk "addAsset note.txt" (addAsset stBad "note.txt" mutableAssetBuf))
mutableAssetBuf.[0] <- byte 'X'

let refAlpha1 = expectOk "commitStage alpha 1.0.0" (commitStage stBad)
checkEq "digest length 64" refAlpha1.DigestHex.Length 64
expectErr "re-commit same staging" AlreadyExists (commitStage stBad)

// Canonical asset ordering -> identical digest regardless of insertion order!
let stDupOrder = expectOk "beginStage dupOrder" (beginStage store "alpha" "1.0.0" TrustedManagedRbo [||] [| "bin/app.rbo" |])
ignore (expectOk "dupOrder add note" (addAsset stDupOrder "note.txt" (utf8 "immutable-payload")))
ignore (expectOk "dupOrder add logo" (addAsset stDupOrder "assets/ui/logo.bin" dataB))
ignore (expectOk "dupOrder add app" (addAsset stDupOrder "bin/app.rbo" dataA))
let refDupOrder = expectOk "idempotent commitStage" (commitStage stDupOrder)
checkEq "idempotent digest matches" refDupOrder refAlpha1

// Same digest + conflicting provenance MUST be rejected!
let stConflict = expectOk "beginStage conflict" (beginStage store "alpha" "1.0.0" UntrustedArtifact [||] [| "bin/app.rbo" |])
ignore (expectOk "conflict add note" (addAsset stConflict "note.txt" (utf8 "immutable-payload")))
ignore (expectOk "conflict add logo" (addAsset stConflict "assets/ui/logo.bin" dataB))
ignore (expectOk "conflict add app" (addAsset stConflict "bin/app.rbo" dataA))
expectErr "conflicting provenance rejected" Denied (commitStage stConflict)

// ============================================================================
printfn "=== 3. Reboot persistence (mountStore) & exact data match ==="
let gen1 = expectOk "bindProfile default v1" (bindProfile store "default" [| refAlpha1 |])
checkEq "initial binding gen" gen1 1L

let store2 = expectOk "mountStore after reboot" (mountStore disk.Backend)
let grantR = expectOk "delegateClosure after reboot" (delegateClosure store2 "default")
let viewR = expectOk "resolve alpha after reboot" (resolve grantR "alpha")
let manR = expectOk "manifest after reboot" (manifest viewR)
checkEq "manifest ref" manR.Ref refAlpha1
checkEq "manifest prov" manR.Provenance TrustedManagedRbo
checkEq "manifest asset order" (manR.Assets |> Array.map (fun a -> a.Path)) [| "assets/ui/logo.bin"; "bin/app.rbo"; "note.txt" |]
checkEq "openAsset app exact" (expectOk "openAsset app" (openAsset viewR "bin/app.rbo")) dataA
checkEq "openAsset logo exact" (expectOk "openAsset logo" (openAsset viewR "assets/ui/logo.bin")) dataB
checkEq "openAsset note immutable" (expectOk "openAsset note" (openAsset viewR "note.txt")) (utf8 "immutable-payload")
expectErr "openAsset missing" NotFound (openAsset viewR "no/such/file")

// ============================================================================
printfn "=== 4. Closure scoping, upgrade, rollback & revokeProfileGrants ==="
let stAlpha2 = expectOk "beginStage alpha2" (beginStage store2 "alpha" "2.0.0" TrustedManagedRbo [||] [| "bin/app.rbo" |])
ignore (expectOk "add alpha2 app" (addAsset stAlpha2 "bin/app.rbo" (utf8 "v2")))
let refAlpha2 = expectOk "commit alpha2" (commitStage stAlpha2)

let stBeta = expectOk "beginStage beta" (beginStage store2 "beta" "1.0.0" UntrustedArtifact [||] [| "main.wasm" |])
ignore (expectOk "add beta wasm" (addAsset stBeta "main.wasm" (utf8 "wasm-bytes")))
let refBeta = expectOk "commit beta" (commitStage stBeta)

// Uninstalled ref rejected by bindProfile
let fakeRef = { Name = "ghost"; Version = "0.1"; DigestHex = String('0', 64) }
expectErr "bindProfile missing ref" NotFound (bindProfile store2 "default" [| fakeRef |])
// Duplicate package name in closure rejected
expectErr "bindProfile dup name" AlreadyExists (bindProfile store2 "default" [| refAlpha1; refAlpha2 |])

// grantR only contains alpha -> beta MUST be denied!
expectErr "resolve unlisted pkg denied" Denied (resolve grantR "beta")

// Upgrade default profile to alpha v2 + beta
let gen2 = expectOk "bindProfile upgrade" (bindProfile store2 "default" [| refAlpha2; refBeta |])
check "gen2 > gen1" (gen2 > gen1)
let grantV2 = expectOk "delegateClosure v2" (delegateClosure store2 "default")
let viewA2 = expectOk "resolve alpha v2" (resolve grantV2 "alpha")
checkEq "alpha v2 version" (expectOk "manifest v2" (manifest viewA2)).Ref.Version "2.0.0"
checkEq "alpha v2 payload" (expectOk "openAsset v2" (openAsset viewA2 "bin/app.rbo")) (utf8 "v2")
let viewBeta = expectOk "resolve beta" (resolve grantV2 "beta")

// Provenance gate: requireTrustedRbo admits TrustedManagedRbo, rejects UntrustedArtifact!
checkEq "requireTrustedRbo trusted" (expectOk "trusted rbo" (requireTrustedRbo viewA2 "bin/app.rbo")) (utf8 "v2")
expectErr "requireTrustedRbo untrusted" UntrustedForNative (requireTrustedRbo viewBeta "main.wasm")

// Rollback default profile to alpha v1
let gen3 = expectOk "bindProfile rollback" (bindProfile store2 "default" [| refAlpha1 |])
check "gen3 > gen2" (gen3 > gen2)
let grantV3 = expectOk "delegateClosure rollback" (delegateClosure store2 "default")
let viewA1Back = expectOk "resolve alpha rollback" (resolve grantV3 "alpha")
checkEq "rollback version" (expectOk "manifest rollback" (manifest viewA1Back)).Ref.Version "1.0.0"
expectErr "rollback denies beta" Denied (resolve grantV3 "beta")

// revokeProfileGrants immediately invalidates ALL grants & live PackageViews (even issued before upgrade/rollback!)
revokeProfileGrants store2 "default"
expectErr "revoked grantR" Revoked (resolve grantR "alpha")
expectErr "revoked grantV2" Revoked (resolve grantV2 "alpha")
expectErr "revoked grantV3" Revoked (resolve grantV3 "alpha")
expectErr "revoked viewR openAsset" Revoked (openAsset viewR "bin/app.rbo")
expectErr "revoked viewA2 manifest" Revoked (manifest viewA2)
expectErr "revoked viewBeta requireTrustedRbo" Revoked (requireTrustedRbo viewBeta "main.wasm")
expectErr "revoked viewA1Back listAssets" Revoked (listAssets viewA1Back)

// Fresh grant after revocation works again
let grantFresh = expectOk "delegateClosure fresh" (delegateClosure store2 "default")
let viewFresh = expectOk "resolve fresh" (resolve grantFresh "alpha")
checkEq "fresh view live" (expectOk "openAsset fresh" (openAsset viewFresh "bin/app.rbo")) dataA

// ============================================================================
printfn "=== 5. asReadOnlyVfs projection (nested dirs, writes denied, revoked) ==="
let vfsBacking = asReadOnlyVfs viewFresh
let vfsProv = VfsScope.createProvider vfsBacking
let vfsGrant =
    match VfsScope.issueRootGrant vfsProv 42L "" VfsScope.ReadWrite 1048576L 100 with
    | VfsScope.Ok g -> g
    | VfsScope.Err e -> failwithf "issueRootGrant failed: %A" e

// Root listing synthesizes "assets" dir, "bin" dir, and "note.txt" file
let rootEntries = expectVfsOk "vfs list root" (VfsScope.list vfsGrant "")
checkEq "root entries names" (rootEntries |> Array.map (fun e -> e.Name)) [| "assets"; "bin"; "note.txt" |]
checkEq "root entries kinds" (rootEntries |> Array.map (fun e -> e.Kind)) [| VfsScope.Dir; VfsScope.Dir; VfsScope.File |]

let uiStat = expectVfsOk "vfs stat assets/ui" (VfsScope.stat vfsGrant "assets/ui")
checkEq "assets/ui is Dir" uiStat.Kind VfsScope.Dir
let uiEntries = expectVfsOk "vfs list assets/ui" (VfsScope.list vfsGrant "assets/ui")
checkEq "assets/ui entry" uiEntries.[0].Name "logo.bin"
checkEq "assets/ui entry size" uiEntries.[0].Size (int64 dataB.Length)

let logoRead = expectVfsOk "vfs read assets/ui/logo.bin" (VfsScope.read vfsGrant "assets/ui/logo.bin")
checkEq "vfs read exact" logoRead dataB
expectVfsErr "vfs read dir" VfsScope.IsDirectory (VfsScope.read vfsGrant "assets/ui")
expectVfsErr "vfs list file" VfsScope.NotDirectory (VfsScope.list vfsGrant "note.txt")
expectVfsErr "vfs stat missing" VfsScope.NotFound (VfsScope.stat vfsGrant "missing")

// Writes/deletes/mkdir are ALWAYS Denied even if VfsScope grant had ReadWrite!
expectVfsErr "vfs write denied" VfsScope.Denied (VfsScope.write vfsGrant "evil.txt" (utf8 "nope"))
expectVfsErr "vfs delete denied" VfsScope.Denied (VfsScope.delete vfsGrant "note.txt")
expectVfsErr "vfs mkdir denied" VfsScope.Denied (VfsScope.mkdir vfsGrant "newdir")
expectVfsErr "raw backing WriteFile denied" VfsScope.Denied (vfsBacking.WriteFile [| "x" |] (utf8 "x"))
expectVfsErr "raw backing Delete denied" VfsScope.Denied (vfsBacking.Delete [| "note.txt" |])
expectVfsErr "raw backing Mkdir denied" VfsScope.Denied (vfsBacking.Mkdir [| "d" |])

// Revoking the profile immediately revokes VfsScope reads/stats/lists while writes stay Denied!
revokeProfileGrants store2 "default"
expectVfsErr "revoked vfs stat" VfsScope.Revoked (VfsScope.stat vfsGrant "note.txt")
expectVfsErr "revoked vfs list" VfsScope.Revoked (VfsScope.list vfsGrant "")
expectVfsErr "revoked vfs read" VfsScope.Revoked (VfsScope.read vfsGrant "note.txt")
expectVfsErr "revoked raw WriteFile still Denied" VfsScope.Denied (vfsBacking.WriteFile [| "x" |] (utf8 "x"))

// ============================================================================
printfn "=== 6. gcUnreferenced reclaims physical blocks ==="
// Tight pool: 24 blocks total.
// Overhead: BL superblocks (2) + BL tables (2) + Pool catalog (2) + idx0 (1) + idx1 (1) = 8 blocks.
// ~16 data blocks free for package blobs!
let tightDisk = BlockLease.createRamBackend 24
let tightStore = expectOk "createStore tight" (createStore tightDisk 4)
let bigPayload1 = makePattern 0xA1uy (BlockLease.BlockSize * 6) // 7 blocks incl header
let bigPayload2 = makePattern 0xB2uy (BlockLease.BlockSize * 6) // 7 blocks incl header
let bigPayload3 = makePattern 0xC3uy (BlockLease.BlockSize * 6) // 7 blocks incl header (won't fit until GC!)

let stP1 = expectOk "stage p1" (beginStage tightStore "p1" "1.0" TrustedManagedRbo [||] [| "blob" |])
ignore (expectOk "add p1" (addAsset stP1 "blob" bigPayload1))
let refP1 = expectOk "commit p1" (commitStage stP1)

let stP2 = expectOk "stage p2" (beginStage tightStore "p2" "1.0" TrustedManagedRbo [||] [| "blob" |])
ignore (expectOk "add p2" (addAsset stP2 "blob" bigPayload2))
let refP2 = expectOk "commit p2" (commitStage stP2)

// Bind profile ONLY to refP2 so refP1 is unreferenced
ignore (expectOk "bind tight p2" (bindProfile tightStore "live" [| refP2 |]))

// Installing p3 must fail with PoolFull before GC
let stP3 = expectOk "stage p3" (beginStage tightStore "p3" "1.0" TrustedManagedRbo [||] [| "blob" |])
ignore (expectOk "add p3" (addAsset stP3 "blob" bigPayload3))
expectErr "p3 fails before GC" (Lease BlockLease.PoolFull) (commitStage stP3)

// GC removes refP1 and reclaims its 7 physical blocks!
let gcCount = expectOk "gcUnreferenced" (gcUnreferenced tightStore)
checkEq "gc removed 1 pkg" gcCount 1

// Now p3 fits!
let refP3 = expectOk "commit p3 after GC" (commitStage stP3)
ignore (expectOk "bind tight p2+p3" (bindProfile tightStore "live" [| refP2; refP3 |]))
let tightRemount = expectOk "remount tight" (mountStore tightDisk)
let tightGrant = expectOk "delegate tight" (delegateClosure tightRemount "live")
let vP3 = expectOk "resolve p3" (resolve tightGrant "p3")
checkEq "p3 data exact" (expectOk "open p3" (openAsset vP3 "blob")) bigPayload3

// ============================================================================
printfn "=== 7. End-to-end ManagedLink.prepareBundle via Packages.requireTrustedRbo ==="
let rboDisk = BlockLease.createRamBackend 256
let rboStore = expectOk "createStore rbo" (createStore rboDisk 8)

let g0Exports =
    [| { Name = "lib_add"; Section = ".text"; Offset = 32; Size = 8; Export = true; Align = 1 }
       { Name = "lib_const"; Section = ".rodata"; Offset = 8; Size = 8; Export = true; Align = 1 } |]
let g0Bytes = makeGuest "core_lib" 4096 128 8 4 g0Exports [||] [| 60 |] 0x10uy

let g1Relocs =
    [| { Ins = 10; Form = 1uy; Pos = 11; Kind = 0uy; Symbol = "lib_add"; Addend = 0L }
       { Ins = 20; Form = 2uy; Pos = 22; Kind = 1uy; Symbol = "lib_const"; Addend = 0L }
       { Ins = 59; Form = 1uy; Pos = 60; Kind = 0uy; Symbol = "gc_collect"; Addend = 0L } |]
let g1Exports =
    [| { Name = "mid_fn"; Section = ".text"; Offset = 8; Size = 8; Export = true; Align = 1 } |]
let g1Bytes = makeGuest "mid_lib" 1024 64 16 3 g1Exports g1Relocs [| 64 |] 0x30uy

let g2Relocs =
    [| { Ins = 8; Form = 1uy; Pos = 9; Kind = 0uy; Symbol = "mid_fn"; Addend = 0L }
       { Ins = 16; Form = 3uy; Pos = 16; Kind = 2uy; Symbol = "lib_add"; Addend = 0L }
       { Ins = 32; Form = 2uy; Pos = 34; Kind = 1uy; Symbol = "__rbt_functable"; Addend = 0L } |]
let g2Bytes = makeGuest "top_app" 2048 128 8 5 [||] g2Relocs [||] 0x70uy
let stubsBytes = makeStubs ()
let runtimeBytes = makeRuntime ()

let stBundle = expectOk "stage trusted bundle" (beginStage rboStore "desktop-bundle" "1.0.0" TrustedManagedRbo [||] [| "top_app.rbo" |])
ignore (expectOk "add core_lib.rbo" (addAsset stBundle "core_lib.rbo" g0Bytes))
ignore (expectOk "add mid_lib.rbo" (addAsset stBundle "mid_lib.rbo" g1Bytes))
ignore (expectOk "add top_app.rbo" (addAsset stBundle "top_app.rbo" g2Bytes))
ignore (expectOk "add stubs.rbo" (addAsset stBundle "stubs.rbo" stubsBytes))
ignore (expectOk "add runtime.rbo" (addAsset stBundle "runtime.rbo" runtimeBytes))
let refBundle = expectOk "commit trusted bundle" (commitStage stBundle)

// Also stage an untrusted package carrying a valid .rbo to confirm gate blocks it!
let stEvil = expectOk "stage untrusted rbo" (beginStage rboStore "untrusted-plugin" "0.1.0" UntrustedArtifact [||] [| "plugin.rbo" |])
ignore (expectOk "add plugin.rbo" (addAsset stEvil "plugin.rbo" g2Bytes))
let refEvil = expectOk "commit untrusted rbo" (commitStage stEvil)

ignore (expectOk "bind native profile" (bindProfile rboStore "native-shell" [| refBundle; refEvil |]))
let nativeGrant = expectOk "delegate native-shell" (delegateClosure rboStore "native-shell")
let bundleView = expectOk "resolve desktop-bundle" (resolve nativeGrant "desktop-bundle")
let evilView = expectOk "resolve untrusted-plugin" (resolve nativeGrant "untrusted-plugin")

// Untrusted plugin MUST be rejected by requireTrustedRbo before ever reaching ManagedLink!
expectErr "gate blocks untrusted rbo" UntrustedForNative (requireTrustedRbo evilView "plugin.rbo")

// Trusted bundle loads strictly via requireTrustedRbo and links cleanly via ManagedLink!
let loadedInputs =
    [| expectOk "load core_lib" (requireTrustedRbo bundleView "core_lib.rbo")
       expectOk "load mid_lib" (requireTrustedRbo bundleView "mid_lib.rbo")
       expectOk "load top_app" (requireTrustedRbo bundleView "top_app.rbo")
       expectOk "load stubs" (requireTrustedRbo bundleView "stubs.rbo")
       expectOk "load runtime" (requireTrustedRbo bundleView "runtime.rbo") |]

let aliases = [| "core_lib"; "mid_lib"; "top_app" |]
match ManagedLink.prepareBundle ManagedLink.defaultBundleSpec aliases loadedInputs with
| None ->
    failed <- failed + 1
    eprintfn "FAIL: ManagedLink.prepareBundle failed on trusted package RBOs"
| Some plan ->
    passed <- passed + 1
    checkEq "bundle SlotCounts" plan.Layout.SlotCounts [| 4; 3; 5 |]
    let ptr = Marshal.AllocHGlobal(plan.Layout.Size)
    try
        Marshal.Copy(Array.zeroCreate<byte> plan.Layout.Size, 0, ptr, plan.Layout.Size)
        check "ManagedLink.link succeeds" (ManagedLink.link plan 0x50000000L (int64 ptr))
    finally
        Marshal.FreeHGlobal(ptr)

// ============================================================================
printfn "=== 8. Corrupt blob detection (bit-flip tamper check) ==="
let corruptDisk = InspectableBackend 64
let cStore = expectOk "createStore corrupt" (createStore corruptDisk.Backend 4)
let cStage = expectOk "stage corrupt" (beginStage cStore "tamper" "1.0.0" TrustedManagedRbo [||] [| "secret.bin" |])
let secret = utf8 "integrity-protected-bytes-1234567890"
ignore (expectOk "add secret" (addAsset cStage "secret.bin" secret))
let cRef = expectOk "commit corrupt" (commitStage cStage)
ignore (expectOk "bind corrupt" (bindProfile cStore "p" [| cRef |]))
let cGrant = expectOk "delegate corrupt" (delegateClosure cStore "p")
let cView = expectOk "resolve corrupt" (resolve cGrant "tamper")
checkEq "clean read before flip" (expectOk "clean openAsset" (openAsset cView "secret.bin")) secret

// Locate the block containing "integrity-protected-bytes" and flip one bit.
let needle = utf8 "integrity-protected-bytes"
let mutable flipped = false
for bi = 0 to corruptDisk.Blocks.Length - 1 do
    if not flipped then
        let blk = corruptDisk.Blocks.[bi]
        for off = 0 to blk.Length - needle.Length do
            if not flipped then
                let mutable m = true
                for k = 0 to needle.Length - 1 do
                    if blk.[off + k] <> needle.[k] then m <- false
                if m then
                    blk.[off] <- blk.[off] ^^^ 0x01uy
                    flipped <- true
check "found and flipped blob byte" flipped
expectErr "corrupt blob rejected" CorruptStore (openAsset cView "secret.bin")

// ============================================================================
printfn "Packages tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1

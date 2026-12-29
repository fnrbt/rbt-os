#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../lib/storage/VfsScope.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../user/packages/packages.fs"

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

/// For rejections whose exact error code is not part of the contract.
let expectRejected (name: string) (r: PackageResult<'T>) =
    match r with
    | Err _ -> passed <- passed + 1
    | Ok v ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected any Err, got Ok %A" name v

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

let expectVfsRejected (name: string) (r: VfsScope.ScopeResult<'T>) =
    match r with
    | VfsScope.Err _ -> passed <- passed + 1
    | VfsScope.Ok _ ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected any VfsScope.Err, got Ok" name

let utf8 (s: string) = Encoding.UTF8.GetBytes s

let makePattern (seed: byte) (len: int) : byte[] =
    let b = Array.zeroCreate<byte> len
    for i = 0 to len - 1 do
        b.[i] <- byte ((int seed * 41 + i * 17 + (i >>> 8) * 13) &&& 0xFF)
    b

let containsBytes (needle: byte[]) (hay: byte[]) : bool =
    MemoryExtensions.IndexOf(ReadOnlySpan<byte>(hay), ReadOnlySpan<byte>(needle)) >= 0

// Inspectable RAM backend: flip bytes, log written block contents, reject writes.
type InspectableBackend(totalBlocks: int) =
    let blocks = Array.init totalBlocks (fun _ -> Array.zeroCreate<byte> BlockLease.BlockSize)
    let writes = ResizeArray<byte[]>()
    member _.Blocks = blocks
    member _.Writes = writes
    member val RejectWrites = false with get, set
    member this.Backend : BlockLease.BlockBackend =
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
              elif this.RejectWrites then
                  false
              else
                  Array.blit src srcOff blocks.[int blk] 0 BlockLease.BlockSize
                  writes.Add(Array.sub src srcOff BlockLease.BlockSize)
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
expectErr "segment too long" InvalidAsset (addAsset stBad (String('x', 256)) (utf8 "x"))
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
printfn "=== 5. asReadOnlyProvider projection (nested dirs, imports, writes denied, revoked) ==="
let vfsBacking = asReadOnlyVfs viewFresh
let vfsProv = asReadOnlyProvider viewFresh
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
check "provider policy forbids writes" (not (VfsScope.canWriteAt vfsGrant ""))

// Import is the only document capability offered, and the only one that works.
checkEq "package capabilities"
    (expectVfsOk "documentCapabilities" (VfsScope.documentCapabilities vfsGrant "note.txt"))
    { VfsScope.noDocumentCapabilities with VfsScope.ImportBlob = true }
expectVfsErr "documents unsupported" VfsScope.Unsupported (VfsScope.openDocument vfsGrant 42L "note.txt" VfsScope.ReadOnly)

// dataB spans several blocks; its exact size is the smallest accepted bound.
let logoPath = "assets/ui/logo.bin"
expectVfsErr "import over bound" VfsScope.QuotaExceeded (VfsScope.importBlob vfsGrant 42L logoPath (dataB.Length - 1))
expectVfsErr "import missing" VfsScope.NotFound (VfsScope.importBlob vfsGrant 42L "missing" 4096)
expectVfsRejected "import directory" (VfsScope.importBlob vfsGrant 42L "assets/ui" 4096)
let logoBlob = expectVfsOk "import at bound" (VfsScope.importBlob vfsGrant 42L logoPath dataB.Length)
let logoBytes = expectVfsOk "read import" (VfsScope.readBlob logoBlob 0L dataB.Length)
checkEq "import exact" logoBytes dataB
checkEq "import range" (expectVfsOk "read import range" (VfsScope.readBlob logoBlob 4090L 20)) (Array.sub dataB 4090 20)

// Changing returned bytes affects neither the import nor the package.
logoBytes.[0] <- logoBytes.[0] ^^^ 0xFFuy
checkEq "import immutable" (expectVfsOk "reread import" (VfsScope.readBlob logoBlob 0L dataB.Length)) dataB
checkEq "package immutable" (expectVfsOk "reread asset" (VfsScope.read vfsGrant logoPath)) dataB
VfsScope.closeBlob logoBlob
expectVfsErr "closed import" VfsScope.Closed (VfsScope.readBlob logoBlob 0L 1)

// An open import and a captured directory both end with the profile grant.
let noteBlob = expectVfsOk "import before revoke" (VfsScope.importBlob vfsGrant 42L "note.txt" 4096)
checkEq "import live before revoke" (expectVfsOk "read before revoke" (VfsScope.readBlob noteBlob 0L 9)) (utf8 "immutable")
let uiLive : unit -> bool = expectVfsOk "capture assets/ui" (VfsScope.captureDirectory vfsGrant "assets/ui")
check "captured directory live" (uiLive ())

// Revoking the profile immediately revokes VfsScope reads/stats/lists while writes stay Denied!
revokeProfileGrants store2 "default"
expectVfsErr "revoked open import" VfsScope.Revoked (VfsScope.readBlob noteBlob 0L 1)
check "revoked captured directory not live" (not (uiLive ()))
expectVfsErr "revoked vfs stat" VfsScope.Revoked (VfsScope.stat vfsGrant "note.txt")
expectVfsErr "revoked vfs list" VfsScope.Revoked (VfsScope.list vfsGrant "")
expectVfsErr "revoked vfs read" VfsScope.Revoked (VfsScope.read vfsGrant "note.txt")
check "revoked vfs grant not live" (not (VfsScope.isLive vfsGrant))
expectVfsErr "revoked vfs import" VfsScope.Revoked (VfsScope.importBlob vfsGrant 42L "note.txt" 4096)
expectVfsErr "revoked raw WriteFile still Denied" VfsScope.Denied (vfsBacking.WriteFile [| "x" |] (utf8 "x"))

// Uninstalling the package ends provider grants even without a profile revocation.
let viewGc = expectOk "resolve before gc" (resolve (expectOk "delegate before gc" (delegateClosure store2 "default")) "alpha")
let gcGrant = expectVfsOk "grant before gc" (VfsScope.issueRootGrant (asReadOnlyProvider viewGc) 42L "" VfsScope.ReadOnly 1048576L 100)
expectOk "rebind before gc" (bindProfile store2 "default" [| refAlpha2 |]) |> ignore
check "unbound but installed stays live" (VfsScope.isLive gcGrant)
checkEq "gc alpha v1 and beta" (expectOk "gc projected package" (gcUnreferenced store2)) 2
check "uninstalled vfs grant not live" (not (VfsScope.isLive gcGrant))
expectVfsErr "uninstalled vfs import" VfsScope.Revoked (VfsScope.importBlob gcGrant 42L "note.txt" 4096)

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
let cStage = expectOk "stage corrupt" (beginStage cStore "tamper" "1.0.0" UntrustedArtifact [||] [| "secret.bin" |])
let secret = utf8 "integrity-protected-bytes-1234567890"
ignore (expectOk "add secret" (addAsset cStage "secret.bin" secret))
let cRef = expectOk "commit corrupt" (commitStage cStage)
ignore (expectOk "bind corrupt" (bindProfile cStore "p" [| cRef |]))
let cGrant = expectOk "delegate corrupt" (delegateClosure cStore "p")
let cView = expectOk "resolve corrupt" (resolve cGrant "tamper")
checkEq "clean read before flip" (expectOk "clean openAsset" (openAsset cView "secret.bin")) secret
let cLength = (expectOk "export before flip" (exportBlob cStore cRef)).Length
checkEq "verified before flip" (expectOk "hasVerifiedBlob before flip" (hasVerifiedBlob cStore cRef cLength)) true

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
expectErr "corrupt blob not verified" CorruptStore (hasVerifiedBlob cStore cRef cLength)
expectErr "corrupt blob not exported" CorruptStore (exportBlob cStore cRef)
expectErr "corrupt blob not activated" CorruptStore (activateRelease cStore "release" 1L [| cRef |] [| cLength |])
checkEq "corrupt activation leaves high water" (expectOk "corrupt high water" (releaseHighWater cStore "release")) 0L

// ============================================================================
printfn "=== 9. Release transfer, activation, rollback & GC (publisher -> client) ==="
// Repeated markers put a recognizable string in every payload block.
let payloadOf (marker: string) = utf8 (String.replicate 400 marker)
let publish store name version provenance deps marker =
    let st = expectOk ("stage " + marker) (beginStage store name version provenance deps [| "main.wasm" |])
    expectOk ("add " + marker) (addAsset st "main.wasm" (payloadOf marker))
    expectOk ("commit " + marker) (commitStage st)

let publisher = expectOk "createStore publisher" (createStore (BlockLease.createRamBackend 128) 8)
let shared = publish publisher "shared" "1.0.0" UntrustedArtifact [||] "shared-payload|"
let app1 = publish publisher "app" "1.0.0" UntrustedArtifact [| shared |] "app-v1-payload|"
let app2 = publish publisher "app" "2.0.0" UntrustedArtifact [| shared |] "app-v2-payload|"
let app3 = publish publisher "app" "3.0.0" UntrustedArtifact [| shared |] "app-v3-payload|"
let exported (r: PackageRef) =expectOk ("export " + r.Version) (exportBlob publisher r)
let rawShared, raw1, raw2, raw3 = exported shared, exported app1, exported app2, exported app3

let clientDisk = InspectableBackend 128
let mutable client = expectOk "createStore client" (createStore clientDisk.Backend 8)
let remount () = client <- expectOk "remount client" (mountStore clientDisk.Backend)
let writesOf (marker: string) = clientDisk.Writes |> Seq.filter (containsBytes (utf8 marker)) |> Seq.length
let has (r: PackageRef) (raw: byte[]) =expectOk ("hasVerifiedBlob " + r.Version) (hasVerifiedBlob client r raw.Length)
let checkActive name refs highWater =
    checkEq (name + " refs") (expectOk (name + " profileRefs") (profileRefs client "live")) refs
    checkEq (name + " high water") (expectOk (name + " releaseHighWater") (releaseHighWater client "live")) highWater
let activate generation (blobs: (PackageRef * byte[])[]) =
    activateRelease client "live" generation (Array.map fst blobs) (blobs |> Array.map (fun (_, raw) -> raw.Length))

// Untrusted import: every malformed blob is rejected and leaves nothing installed.
let mutated off mask =
    let bad = Array.copy rawShared
    bad.[off] <- bad.[off] ^^^ mask
    bad
checkEq "absent high water" (expectOk "absent releaseHighWater" (releaseHighWater client "live")) 0L
expectRejected "import tampered payload" (importBlob client shared (mutated (rawShared.Length - 1) 1uy))
expectRejected "import provenance flip" (importBlob client shared (mutated 8 1uy)) // header provenance: untrusted -> trusted
expectRejected "import padded" (importBlob client shared (Array.append rawShared [| 0uy |]))
expectRejected "import truncated" (importBlob client shared (Array.sub rawShared 0 (rawShared.Length - 1)))
expectRejected "import under wrong ref" (importBlob client app1 rawShared)
checkEq "rejected imports not installed" (has shared rawShared) false

expectOk "import shared" (importBlob client shared rawShared)
expectOk "import app1" (importBlob client app1 raw1)
checkEq "import/export exact" (expectOk "client export" (exportBlob client shared)) rawShared
expectRejected "hasVerifiedBlob wrong length" (hasVerifiedBlob client shared (rawShared.Length + 1))
expectRejected "hasVerifiedBlob mismatched ref" (hasVerifiedBlob client { Name = "shared"; Version = "9.9.9"; DigestHex = shared.DigestHex } rawShared.Length)

// Same digest already installed as trusted must not be aliased by an untrusted import.
let trustedStore = expectOk "createStore trusted" (createStore (BlockLease.createRamBackend 64) 4)
let trustedShared = publish trustedStore "shared" "1.0.0" TrustedManagedRbo [||] "shared-payload|"
checkEq "trusted twin has same digest" trustedShared shared
expectRejected "import provenance conflict" (importBlob trustedStore shared rawShared)

expectRejected "activate wrong length" (activateRelease client "live" 10L [| app1; shared |] [| raw1.Length; rawShared.Length + 1 |])
expectRejected "activate incomplete closure" (activate 10L [| app1, raw1 |])
checkEq "rejected activation high water" (expectOk "rejected releaseHighWater" (releaseHighWater client "live")) 0L
expectOk "activate v1" (activate 10L [| shared, rawShared; app1, raw1 |])
checkActive "v1" [| app1; shared |] 10L

// Upgrade: only the replaced package's payload may reach the disk.
clientDisk.Writes.Clear()
checkEq "shared already present" (has shared rawShared) true
expectOk "reimport shared" (importBlob client shared rawShared)
expectRejected "tampered reimport" (importBlob client shared (mutated (rawShared.Length - 1) 1uy))
expectOk "import app2" (importBlob client app2 raw2)
let release2 = [| app2, raw2; shared, rawShared |]
expectRejected "activate duplicate names" (activate 11L (Array.append [| app1, raw1 |] release2))
expectErr "replay same generation" Denied (activate 10L release2)
expectErr "replay older generation" Denied (activate 9L release2)

clientDisk.RejectWrites <- true
expectRejected "interrupted activation" (activate 11L release2)
clientDisk.RejectWrites <- false
remount ()
checkActive "after interruption" [| app1; shared |] 10L

// Candidate index writes land but their flush fails once: the store must invalidate
// that candidate, so a remount selects the old release. Retry only after remounting.
let mutable failNextFlush = false
let flakyBackend : BlockLease.BlockBackend =
    { clientDisk.Backend with
        BlockLease.Flush = fun () ->
            if failNextFlush then
                failNextFlush <- false
                false
            else true }
client <- expectOk "mount flaky flush" (mountStore flakyBackend)
let writesBeforeFlushFailure = clientDisk.Writes.Count
failNextFlush <- true
expectErr "activation flush failure" (Lease BlockLease.IoError) (activate 11L release2)
check "flush failure consumed" (not failNextFlush)
check "candidate index written before flush failure" (clientDisk.Writes.Count > writesBeforeFlushFailure)
remount ()
checkActive "remounted after flush failure" [| app1; shared |] 10L

expectOk "activate v2" (activate 11L release2)
checkActive "v2" [| app2; shared |] 11L
checkEq "shared payload not rewritten" (writesOf "shared-payload|") 0
checkEq "app1 payload not rewritten" (writesOf "app-v1-payload|") 0
check "app2 payload written" (writesOf "app-v2-payload|" > 0)

// Current and previous generations both survive GC and remount.
checkEq "gc retains both generations" (expectOk "gc v2" (gcUnreferenced client)) 0
remount ()
checkActive "v2 remounted" [| app2; shared |] 11L
check "both generations present" (has app1 raw1 && has app2 raw2 && has shared rawShared)

expectOk "rollback" (rollbackRelease client "live")
remount ()
checkActive "rolled back" [| app1; shared |] 11L
let rolledBack = expectOk "resolve rolled back" (resolve (expectOk "delegate rolled back" (delegateClosure client "live")) "app")
checkEq "rolled back asset exact" (expectOk "open rolled back" (openAsset rolledBack "main.wasm")) (payloadOf "app-v1-payload|")
checkEq "rolled back blob exact" (expectOk "export rolled back" (exportBlob client app1)) raw1
expectErr "replay after rollback" Denied (activate 11L release2)

// v3 supersedes v1, so the abandoned v2 payload becomes collectable.
expectOk "import app3" (importBlob client app3 raw3)
expectOk "activate v3" (activate 12L [| app3, raw3; shared, rawShared |])
checkEq "gc frees superseded" (expectOk "gc v3" (gcUnreferenced client)) 1
remount ()
checkActive "v3" [| app3; shared |] 12L
checkEq "app2 removed" (has app2 raw2) false
check "app2 blocks reclaimed" (clientDisk.Blocks |> Array.forall (containsBytes (utf8 "app-v2-payload|") >> not))
check "v1 and v3 retained" (has app1 raw1 && has app3 raw3 && has shared rawShared)

// ============================================================================
printfn "=== 10. Network activation cannot select trusted packages or take over local profiles ==="
let lengthIn store (r: PackageRef) = (expectOk ("local export " + r.Name) (exportBlob store r)).Length
let trustedLen = lengthIn trustedStore trustedShared
let dependent = publish trustedStore "app" "1.0.0" UntrustedArtifact [| trustedShared |] "trusted-dep-payload|"
let dependentLen = lengthIn trustedStore dependent
expectErr "hasVerifiedBlob trusted" Denied (hasVerifiedBlob trustedStore trustedShared trustedLen)
expectErr "activate trusted" Denied (activateRelease trustedStore "net" 1L [| trustedShared |] [| trustedLen |])
expectErr "activate trusted dependency" Denied
    (activateRelease trustedStore "net" 1L [| dependent; trustedShared |] [| dependentLen; trustedLen |])
checkEq "trusted activation high water" (expectOk "net releaseHighWater" (releaseHighWater trustedStore "net")) 0L
expectErr "trusted activation leaves no profile" NotFound (delegateClosure trustedStore "net")

// Local administration and native loading of the same package still work.
checkEq "local bind trusted" (expectOk "bind trusted" (bindProfile trustedStore "local" [| trustedShared |])) 1L
let localView = expectOk "resolve local" (resolve (expectOk "delegate local" (delegateClosure trustedStore "local")) "shared")
checkEq "local trusted load" (expectOk "load trusted" (requireTrustedRbo localView "main.wasm")) (payloadOf "shared-payload|")

// An untrusted ref isolates the bound-profile rule: the same activation is
// denied on an ordinary profile and accepted on an unbound one.
let plain = publish trustedStore "plain" "1.0.0" UntrustedArtifact [||] "plain-payload|"
let plainLen = lengthIn trustedStore plain
checkEq "ordinary bind" (expectOk "bind ordinary" (bindProfile trustedStore "ordinary" [| plain |])) 1L
expectErr "first activation on bound profile" Denied (activateRelease trustedStore "ordinary" 1L [| plain |] [| plainLen |])
checkEq "ordinary high water" (expectOk "ordinary releaseHighWater" (releaseHighWater trustedStore "ordinary")) 0L
checkEq "ordinary profile still local" (expectOk "rebind ordinary" (bindProfile trustedStore "ordinary" [| plain |])) 2L
expectOk "activation on unbound profile" (activateRelease trustedStore "net" 1L [| plain |] [| plainLen |])

// ============================================================================
// Shared helpers for durable roots, leases, import pins and crash recovery.
let newClient (blocks: int) =
    let disk = InspectableBackend(blocks)
    disk, expectOk "createStore fresh client" (createStore disk.Backend 8)

let importInto store (r: PackageRef) (raw: byte[]) =
    expectOk (sprintf "import %s %s" r.Name r.Version) (importBlob store r raw)

let intact store (r: PackageRef) (raw: byte[]) =
    expectOk (sprintf "verify %s %s" r.Name r.Version) (hasVerifiedBlob store r raw.Length)

let gcRemoves name expected store = checkEq name (expectOk name (gcUnreferenced store)) expected

let checkRoot name store key (refs: PackageRef[]) =
    checkEq name (expectOk (name + " rootRefs") (rootRefs store key)) refs

/// An absent root may be reported as NotFound or as an empty closure.
let rootGone store key =
    match rootRefs store key with
    | Ok refs -> refs.Length = 0
    | Err NotFound -> true
    | Err _ -> false

let openLeased name grant (r: PackageRef) =
    expectOk (name + " openAsset") (openAsset (expectOk (name + " resolveRef") (resolveRef grant r)) "main.wasm")

/// Occurrences of `marker` across every physical block, live or free.
let markerCount (marker: string) (disk: InspectableBackend) =
    let needle = utf8 marker
    let mutable total = 0
    for blk in disk.Blocks do
        let mutable off = 0
        let mutable searching = true
        while searching do
            let hit = MemoryExtensions.IndexOf(ReadOnlySpan<byte>(blk, off, blk.Length - off), ReadOnlySpan<byte>(needle))
            if hit < 0 then
                searching <- false
            else
                total <- total + 1
                off <- off + hit + needle.Length
    total

let closure1, closure2, closure3 = [| app1; shared |], [| app2; shared |], [| app3; shared |]

// ============================================================================
printfn "=== 11. Durable roots: validation, isolation, persistence & physical dedup ==="
let testDurableRoots () =
    let disk, store = newClient 128
    importInto store shared rawShared
    importInto store app1 raw1
    let sharedCopies = markerCount "shared-payload|" disk
    // One copy holds 400 markers, less any that straddle a block boundary.
    check "one physical shared payload" (sharedCopies > 0 && sharedCopies <= 400)

    expectRejected "pin empty closure" (pinRoot store "live" [||])
    expectRejected "pin missing dependency" (pinRoot store "live" [| app1 |])
    expectRejected "pin uninstalled package" (pinRoot store "live" closure2)
    expectRejected "pin duplicate ref" (pinRoot store "live" [| shared; shared |])
    expectRejected "pin wrong ref" (pinRoot store "live" [| { shared with Version = "9.9.9" } |])
    expectRejected "pin empty key" (pinRoot store "" closure1)
    expectRejected "pin internal key" (pinRoot store (string (char 1) + "live") closure1)
    check "rejected pins leave no root" (rootGone store "live")

    // Neither the caller's array nor a returned array aliases the stored root.
    let input = [| shared; app1 |]
    expectOk "pin live" (pinRoot store "live" input)
    input.[0] <- app2
    let returned = expectOk "rootRefs live" (rootRefs store "live")
    checkEq "root refs sorted" returned closure1
    returned.[0] <- app3
    checkRoot "root refs defensive" store "live" closure1

    // A root retains bytes; it is not a profile, a release or an access grant.
    expectErr "root is not a grant" NotFound (delegateClosure store "live")
    expectErr "root is not a profile" NotFound (profileRefs store "live")
    checkEq "root is not a release" (expectOk "root high water" (releaseHighWater store "live")) 0L

    // A local profile with the same key is independent in both directions.
    checkEq "bind same key" (expectOk "bind live" (bindProfile store "live" [| shared |])) 1L
    checkRoot "bind leaves root" store "live" closure1
    let lease = expectOk "lease live" (leaseRoot store "live")
    revokeProfileGrants store "live"
    checkEq "profile revocation leaves root lease" (openLeased "root lease" lease app1) (payloadOf "app-v1-payload|")
    closeLease lease

    // Two pinned generations and an import pin share one physical dependency.
    disk.Writes.Clear()
    importInto store shared rawShared
    importInto store app2 raw2
    expectOk "pin next" (pinRoot store "next" closure2)
    let importing = expectOk "import v3" (beginImport store closure3)
    importInto store shared rawShared
    importInto store app3 raw3
    expectOk "pin third" (pinRoot store "third" closure3)
    endImport importing
    gcRemoves "gc keeps every generation" 0 store
    checkEq "shared payload stored once" (markerCount "shared-payload|" disk) sharedCopies
    let rewritten (marker: string) = disk.Writes |> Seq.filter (containsBytes (utf8 marker)) |> Seq.length
    checkEq "shared payload never rewritten" (rewritten "shared-payload|") 0
    checkEq "app1 payload never rewritten" (rewritten "app-v1-payload|") 0
    check "new payloads written" (rewritten "app-v2-payload|" > 0 && rewritten "app-v3-payload|" > 0)

    let store = expectOk "remount roots" (mountStore disk.Backend)
    checkRoot "live persisted" store "live" closure1
    checkRoot "next persisted" store "next" closure2
    checkRoot "third persisted" store "third" closure3

    // Dropping a root releases only its own hold.
    expectOk "drop live" (dropRoot store "live")
    gcRemoves "gc dropped generation" 1 store
    check "live root gone" (rootGone store "live")
    checkEq "app1 blocks reclaimed" (markerCount "app-v1-payload|" disk) 0
    checkEq "drop leaves same-key profile" (expectOk "profile after drop" (profileRefs store "live")) [| shared |]
    expectOk "drop next" (dropRoot store "next")
    expectOk "drop third" (dropRoot store "third")
    gcRemoves "gc remaining generations" 2 store
    let store = expectOk "remount after drops" (mountStore disk.Backend)
    check "drops persisted" (rootGone store "live" && rootGone store "next" && rootGone store "third")
    check "profile alone retains shared" (intact store shared rawShared)
testDurableRoots ()

let testTrustedRoots () =
    expectRejected "pin trusted" (pinRoot trustedStore "root" [| trustedShared |])
    expectRejected "pin trusted dependency" (pinRoot trustedStore "root" [| dependent; trustedShared |])
    check "trusted pins leave no root" (rootGone trustedStore "root")

    // An import pin on the digest does not let trusted bytes in from outside.
    let _, store = newClient 64
    let rawTrusted = expectOk "export trusted" (exportBlob trustedStore trustedShared)
    let pin = expectOk "pin trusted digest" (beginImport store [| shared |])
    expectErr "import trusted bytes" Denied (importBlob store shared rawTrusted)
    checkEq "trusted bytes not installed" (intact store shared rawShared) false
    endImport pin
testTrustedRoots ()

// ============================================================================
printfn "=== 12. replaceRoots is atomic; release generations stay protected ==="
let testReplaceRoots () =
    let disk, store = newClient 128
    for r, raw in [| shared, rawShared; app1, raw1; app2, raw2; app3, raw3 |] do
        importInto store r raw
    expectOk "pin a" (pinRoot store "a" closure1)
    expectOk "pin b" (pinRoot store "b" closure2)
    let unchanged name store =
        checkRoot (name + " keeps a") store "a" closure1
        checkRoot (name + " keeps b") store "b" closure2
    let keys = [| "a"; "b" |]
    expectRejected "replace length mismatch" (replaceRoots store keys [| closure3 |])
    unchanged "length mismatch" store
    expectRejected "replace with one open closure" (replaceRoots store keys [| closure3; [| app1 |] |])
    unchanged "open closure" store

    disk.RejectWrites <- true
    expectRejected "replace without writes" (replaceRoots store keys [| closure3; [||] |])
    disk.RejectWrites <- false
    let store = expectOk "remount failed replace" (mountStore disk.Backend)
    unchanged "failed replace" store

    expectOk "replace a, drop b" (replaceRoots store keys [| closure3; [||] |])
    let store = expectOk "remount replaced" (mountStore disk.Backend)
    checkRoot "a replaced" store "a" closure3
    check "b dropped" (rootGone store "b")
    gcRemoves "gc replaced generations" 2 store
    check "replacement intact" (intact store app3 raw3 && intact store shared rawShared)
testReplaceRoots ()

let testReleaseProtection () =
    let disk, store = newClient 128
    for r, raw in [| shared, rawShared; app1, raw1; app2, raw2; app3, raw3 |] do
        importInto store r raw
    expectOk "machine v1" (activateRelease store "live" 1L closure1 [| raw1.Length; rawShared.Length |])
    expectOk "machine v2" (activateRelease store "live" 2L closure2 [| raw2.Length; rawShared.Length |])
    expectOk "pin beside release" (pinRoot store "live" closure3)
    gcRemoves "gc keeps root, current and previous" 0 store
    expectOk "drop beside release" (dropRoot store "live")
    gcRemoves "gc removes only the root's package" 1 store

    let store = expectOk "remount machine" (mountStore disk.Backend)
    checkEq "current release" (expectOk "current refs" (profileRefs store "live")) closure2
    checkEq "release high water" (expectOk "machine high water" (releaseHighWater store "live")) 2L
    check "current and previous intact" (intact store app1 raw1 && intact store app2 raw2 && intact store shared rawShared)
    expectOk "previous still activates" (rollbackRelease store "live")
    checkEq "previous release" (expectOk "previous refs" (profileRefs store "live")) closure1
testReleaseProtection ()

// ============================================================================
printfn "=== 13. Leases are exact snapshots that hold their blobs until closed ==="
let testLeases () =
    let disk, store = newClient 128
    for r, raw in [| shared, rawShared; app1, raw1; app2, raw2 |] do
        importInto store r raw
    expectOk "pin leased" (pinRoot store "r" closure1)
    expectRejected "lease missing root" (leaseRoot store "missing")
    expectRejected "lease uninstalled" (leaseRefs store closure3)

    let first = expectOk "leaseRoot" (leaseRoot store "r")
    let second = expectOk "leaseRefs" (leaseRefs store closure1)
    let view = expectOk "resolve leased app" (resolveRef first app1)
    let dependencyView = expectOk "resolve leased shared" (resolveRef first shared)
    let secondView = expectOk "resolve second lease" (resolveRef second app1)
    expectRejected "installed but unleased ref" (resolveRef first app2)
    expectRejected "wrong version" (resolveRef first { app1 with Version = "9.9.9" })
    expectRejected "wrong digest" (resolveRef first { app1 with DigestHex = app2.DigestHex })

    expectOk "replace leased root" (replaceRoots store [| "r" |] [| closure2 |])
    gcRemoves "gc keeps leased generation" 0 store
    checkEq "old view readable" (expectOk "open old view" (openAsset view "main.wasm")) (payloadOf "app-v1-payload|")
    checkEq "old lease resolves" (openLeased "old lease" first app1) (payloadOf "app-v1-payload|")
    expectRejected "old lease excludes new generation" (resolveRef first app2)
    let current = expectOk "lease replaced root" (leaseRoot store "r")
    checkEq "new lease resolves" (openLeased "new lease" current app2) (payloadOf "app-v2-payload|")
    expectRejected "new lease excludes old generation" (resolveRef current app1)

    closeLease first
    closeLease first
    expectErr "closed lease" Revoked (resolveRef first app1)
    expectErr "closed app view" Revoked (openAsset view "main.wasm")
    expectErr "closed dependency view" Revoked (manifest dependencyView)
    gcRemoves "gc keeps second lease" 0 store
    checkEq "second lease unaffected" (expectOk "open second" (openAsset secondView "main.wasm")) (payloadOf "app-v1-payload|")

    closeLease second
    gcRemoves "gc reclaims closed generation" 1 store
    checkEq "closed generation erased" (markerCount "app-v1-payload|" disk) 0
    checkEq "current lease survives" (openLeased "current lease" current app2) (payloadOf "app-v2-payload|")
    closeLease current
testLeases ()

// ============================================================================
printfn "=== 14. Import pins: interleaving, staged commits, foreign pins & remount ==="
let testImportPins () =
    let disk, store = newClient 128
    let stageApp1 target =
        let st = expectOk "stage pinned app" (beginStage target "app" "1.0.0" UntrustedArtifact [| shared |] [| "main.wasm" |])
        expectOk "add pinned app" (addAsset st "main.wasm" (payloadOf "app-v1-payload|"))
        st

    // Two imports overlap on `shared`, and every step may race with GC.
    let pinA = expectOk "beginImport a" (beginImport store closure1)
    let pinB = expectOk "beginImport b" (beginImport store closure2)
    importInto store shared rawShared
    gcRemoves "gc during import" 0 store
    importInto store app1 raw1
    importInto store shared rawShared
    importInto store app2 raw2
    gcRemoves "gc keeps both imports" 0 store
    check "import creates no root" (rootGone store "kept")
    expectRejected "import grants no lease" (leaseRoot store "kept")
    expectErr "import grants no profile" NotFound (delegateClosure store "kept")

    endImport pinA
    gcRemoves "gc ended import" 1 store
    checkEq "ended import removed" (intact store app1 raw1) false
    endImport pinA
    gcRemoves "repeated endImport releases nothing" 0 store
    check "other import intact" (intact store app2 raw2 && intact store shared rawShared)
    expectOk "pin finished import" (pinRoot store "kept" closure2)
    endImport pinB
    gcRemoves "root takes over from import" 0 store

    // A pin opened after installation holds what is already present.
    let pinC = expectOk "beginImport present" (beginImport store closure2)
    expectOk "drop kept" (dropRoot store "kept")
    gcRemoves "pin holds present packages" 0 store
    endImport pinC
    gcRemoves "gc released present packages" 2 store

    // commitPinned extends an empty pin, for new and already installed packages.
    let pinD = expectOk "beginImport empty" (beginImport store [||])
    let pinE = expectOk "beginImport second empty" (beginImport store [||])
    checkEq "commitPinned ref" (expectOk "commitPinned new" (commitPinned pinD (stageApp1 store))) app1
    gcRemoves "commitPinned holds new package" 0 store
    checkEq "commitPinned existing ref" (expectOk "commitPinned existing" (commitPinned pinE (stageApp1 store))) app1
    endImport pinD
    gcRemoves "commitPinned holds existing package" 0 store
    endImport pinE
    gcRemoves "gc ended staged pins" 1 store
    expectRejected "commitPinned after endImport" (commitPinned pinE (stageApp1 store))

    let _, otherStore = newClient 64
    let foreign = expectOk "beginImport foreign" (beginImport otherStore [||])
    expectRejected "commitPinned foreign pin" (commitPinned foreign (stageApp1 store))
    check "foreign commit installs nothing" (not (intact store app1 raw1) && not (intact otherStore app1 raw1))
    endImport foreign

    // Pins and leases are process state: neither survives a remount.
    expectOk "pin before remount" (beginImport store closure1) |> ignore
    importInto store shared rawShared
    importInto store app1 raw1
    expectOk "lease before remount" (leaseRefs store closure1) |> ignore
    gcRemoves "gc before remount" 0 store
    let store = expectOk "remount transient" (mountStore disk.Backend)
    check "imports persisted" (intact store shared rawShared && intact store app1 raw1)
    gcRemoves "remount drops transient holds" 2 store
    checkEq "transient payload erased" (markerCount "app-v1-payload|" disk) 0
testImportPins ()

// ============================================================================
printfn "=== 15. The alternate index stays usable after GC ==="
let testAlternateIndex () =
    let disk, store = newClient 128
    for r, raw in [| shared, rawShared; app1, raw1; app2, raw2 |] do
        importInto store r raw
    expectOk "pin before gc" (pinRoot store "r" closure1)
    expectOk "replace before gc" (replaceRoots store [| "r" |] [| closure2 |])
    gcRemoves "gc superseded root" 1 store

    // Index header: "RPKI" magic at 0, i64 sequence at 8, header CRC at 28.
    let indexes = disk.Blocks |> Array.filter (fun (blk: byte[]) -> BitConverter.ToUInt32(blk, 0) = 0x494B5052u)
    checkEq "both index slots written" indexes.Length 2
    let newest = indexes |> Array.maxBy (fun (blk: byte[]) -> BitConverter.ToInt64(blk, 8))
    newest.[28] <- newest.[28] ^^^ 1uy

    // Falling back must not revive a root whose blobs GC already deleted.
    let store = expectOk "mount alternate index" (mountStore disk.Backend)
    checkRoot "alternate root" store "r" closure2
    checkEq "alternate omits deleted package" (intact store app1 raw1) false
    check "alternate closure intact" (intact store app2 raw2 && intact store shared rawShared)
    gcRemoves "gc from alternate index" 0 store
    let lease = expectOk "lease alternate" (leaseRoot store "r")
    checkEq "alternate payload" (openLeased "alternate" lease app2) (payloadOf "app-v2-payload|")
    closeLease lease
testAlternateIndex ()

// ============================================================================
printfn "=== 16. Every write/flush cutpoint of import, replaceRoots & GC recovers ==="
let cloneDisk (source: InspectableBackend) =
    let copy = InspectableBackend(source.Blocks.Length)
    for i = 0 to source.Blocks.Length - 1 do
        Array.blit source.Blocks.[i] 0 copy.Blocks.[i] 0 BlockLease.BlockSize
    copy

/// The first `cut` writes and flushes succeed; every later one fails.
let cutBackend (disk: InspectableBackend) (cut: int) =
    let events = ref 0
    let healthy = disk.Backend
    let alive () =
        events.Value <- events.Value + 1
        events.Value <= cut
    let backend : BlockLease.BlockBackend =
        { healthy with
            BlockLease.WriteBlock = (fun blk src off -> alive () && healthy.WriteBlock blk src off)
            BlockLease.Flush = (fun () -> alive () && healthy.Flush ()) }
    events, backend

/// (volumes in the pool, volumes named by the catalog). The pool also holds
/// the catalog's own volume, so a healthy disk has exactly one more.
let volumeCounts (disk: InspectableBackend) =
    let physical =
        match BlockLease.mount disk.Backend with
        | BlockLease.Ok pool -> BlockLease.volumeCount pool
        | BlockLease.Err e -> failwithf "FAIL: mount pool: %A" e
    let named =
        match BlockPool.mountAndOpen disk.Backend with
        | BlockPool.Ok catalog -> (BlockPool.listEntries catalog).Length
        | BlockPool.Err e -> failwithf "FAIL: mount catalog: %A" e
    physical, named

/// Largest volume the pool can still allocate, probed on a copy.
let freeBlocks (disk: InspectableBackend) =
    match BlockLease.mount (cloneDisk disk).Backend with
    | BlockLease.Err e -> failwithf "FAIL: mount pool copy: %A" e
    | BlockLease.Ok pool ->
        let rec largest n =
            if n <= 0 then 0
            else
                match BlockLease.createVolume pool n n with
                | BlockLease.Ok _ -> n
                | BlockLease.Err _ -> largest (n - 1)
        largest disk.Blocks.Length

let testCutpoints () =
    // "kept" never changes; "moving" and "dropped" change together; app3 is garbage.
    let baseDisk, baseStore = newClient 24
    for r, raw in [| shared, rawShared; app1, raw1; app3, raw3 |] do
        importInto baseStore r raw
    for key in [| "kept"; "moving"; "dropped" |] do
        expectOk ("pin " + key) (pinRoot baseStore key closure1)

    let update store =
        let imported = importBlob store app2 raw2
        let replaced = replaceRoots store [| "moving"; "dropped" |] [| closure2; [||] |]
        let collected = gcUnreferenced store
        imported, replaced, collected
    let expectUpdated name store =
        let imported, replaced, collected = update store
        expectOk (name + " import") imported
        expectOk (name + " replaceRoots") replaced
        expectOk (name + " gc") collected
    // Named volumes are both index slots plus one per retained package.
    let checkVolumes name disk packages =
        checkEq (name + " volumes") (volumeCounts disk) (packages + 3, packages + 2)

    // An uninterrupted run defines the cutpoints and the expected free space.
    let cleanDisk = cloneDisk baseDisk
    let events, counting = cutBackend cleanDisk Int32.MaxValue
    let cleanStore = expectOk "mount uninterrupted" (mountStore counting)
    checkEq "uninterrupted gc removes garbage" (expectUpdated "uninterrupted" cleanStore) 1
    let cutpoints = events.Value
    check "update has cutpoints" (cutpoints > 0)
    checkVolumes "uninterrupted" cleanDisk 3
    let expectedFree = freeBlocks cleanDisk

    for cut = 0 to cutpoints - 1 do
        let name = sprintf "cut %d/%d" cut cutpoints
        let disk = cloneDisk baseDisk
        let _, failing = cutBackend disk cut
        let acknowledged =
            match mountStore failing with
            | Err _ -> false
            | Ok store ->
                let _, first, _ = update store
                let _, retry, _ = update store // the device is still dead
                first = Ok () || retry = Ok ()

        // The untouched root is readable before any repair runs.
        let store = expectOk (name + " remount") (mountStore disk.Backend)
        let checkKept stage =
            let label = name + " " + stage
            checkRoot (label + " kept root") store "kept" closure1
            let lease = expectOk (label + " lease") (leaseRoot store "kept")
            checkEq (label + " kept app") (openLeased label lease app1) (payloadOf "app-v1-payload|")
            checkEq (label + " kept dependency") (openLeased label lease shared) (payloadOf "shared-payload|")
            closeLease lease
        checkKept "recovered"

        // Both root changes are visible, or neither is.
        let moving = expectOk (name + " moving refs") (rootRefs store "moving")
        let committed = (moving = closure2)
        if committed then
            check (name + " dropped with move") (rootGone store "dropped")
            check (name + " moved closure intact") (intact store app2 raw2)
        else
            checkEq (name + " moving unchanged") moving closure1
            checkRoot (name + " dropped unchanged") store "dropped" closure1
        check (name + " acknowledged replacement is durable") (committed || not acknowledged)

        // GC converges and leaves no volume orphaned between catalog and pool.
        expectOk (name + " gc") (gcUnreferenced store) |> ignore
        expectOk (name + " gc retry") (gcUnreferenced store) |> ignore
        checkVolumes (name + " collected") disk (if committed then 3 else 2)
        gcRemoves (name + " gc idempotent") 0 store
        checkVolumes (name + " idempotent") disk (if committed then 3 else 2)
        checkKept "collected"

        // Finishing the update reaches the uninterrupted state with no lost capacity.
        if not committed then expectUpdated (name + " finish") store |> ignore
        let store = expectOk (name + " final remount") (mountStore disk.Backend)
        checkRoot (name + " final kept") store "kept" closure1
        checkRoot (name + " final moving") store "moving" closure2
        check (name + " final dropped") (rootGone store "dropped")
        check (name + " final blobs") (intact store shared rawShared && intact store app1 raw1 && intact store app2 raw2)
        checkVolumes (name + " final") disk 3
        checkEq (name + " final free blocks") (freeBlocks disk) expectedFree
testCutpoints ()

// ============================================================================
printfn "=== 17. Every write/flush cutpoint of a fresh store's first import recovers ==="
let testFirstImportCutpoints () =
    // A fresh store has only index slot 0; its first import also creates slot 1.
    let baseDisk, _ = newClient 24
    checkEq "fresh volumes" (volumeCounts baseDisk) (2, 1)

    let cleanDisk = cloneDisk baseDisk
    let events, counting = cutBackend cleanDisk Int32.MaxValue
    importInto (expectOk "mount first import" (mountStore counting)) shared rawShared
    let cutpoints = events.Value
    check "first import has cutpoints" (cutpoints > 0)
    checkEq "first import volumes" (volumeCounts cleanDisk) (4, 3)
    let expectedFree = freeBlocks cleanDisk

    for cut = 0 to cutpoints - 1 do
        let name = sprintf "first import cut %d/%d" cut cutpoints
        let disk = cloneDisk baseDisk
        let _, failing = cutBackend disk cut
        let acknowledged =
            importBlob (expectOk (name + " mount") (mountStore failing)) shared rawShared = Ok ()

        let store = expectOk (name + " remount") (mountStore disk.Backend)
        check (name + " acknowledged import is durable") (not acknowledged || intact store shared rawShared)
        expectOk (name + " gc") (gcUnreferenced store) |> ignore
        gcRemoves (name + " gc again") 0 store
        // Nothing is retained, so only index slots may remain, all of them named.
        let physical, named = volumeCounts disk
        check (name + " collected volumes") (physical = named + 1 && named <= 2)

        importInto store shared rawShared
        let store = expectOk (name + " final remount") (mountStore disk.Backend)
        checkEq (name + " exact contents") (expectOk (name + " export") (exportBlob store shared)) rawShared
        checkEq (name + " final volumes") (volumeCounts disk) (4, 3)
        checkEq (name + " final free blocks") (freeBlocks disk) expectedFree
testFirstImportCutpoints ()

// ============================================================================
printfn "=== 18. GC never sweeps volumes the package store does not own ==="
let testForeignVolumes () =
    let leaseOk name (r: BlockLease.BlockResult<_>) =
        match r with
        | BlockLease.Ok v -> v
        | BlockLease.Err e -> failwithf "FAIL: %s: %A" name e
    let poolOk name (r: BlockPool.CatalogResult<_>) =
        match r with
        | BlockPool.Ok v -> v
        | BlockPool.Err e -> failwithf "FAIL: %s: %A" name e
    let contents = makePattern 0x5Auy BlockLease.BlockSize
    let fill owner =
        let session = leaseOk "foreign session" (BlockLease.delegateSession owner true)
        leaseOk "foreign write" (BlockLease.writeBlock session 0 contents 0)
        leaseOk "foreign flush" (BlockLease.flush session)
        BlockLease.volumeId owner
    let checkForeign name owner =
        let session = leaseOk (name + " session") (BlockLease.delegateSession owner false)
        let actual = Array.zeroCreate<byte> BlockLease.BlockSize
        leaseOk (name + " read") (BlockLease.readBlock session 0 actual 0)
        checkEq (name + " contents") actual contents

    // Named by the catalog, but not a package digest. The unreferenced import
    // gives GC something to collect, so rejecting must also spare the package.
    let namedDisk, namedStore = newClient 24
    importInto namedStore shared rawShared
    let catalog = poolOk "open catalog" (BlockPool.mountAndOpen namedDisk.Backend)
    let namedId = fill (poolOk "provision foreign" (BlockPool.provisionVolume catalog "app/data" 1 1))
    let volumes = volumeCounts namedDisk
    for attempt in [| "first"; "second" |] do
        let name = "named foreign " + attempt
        let store = expectOk (name + " mount") (mountStore namedDisk.Backend)
        expectErr (name + " gc rejected") CorruptStore (gcUnreferenced store)
        check (name + " package kept") (intact store shared rawShared)
        checkEq (name + " volumes kept") (volumeCounts namedDisk) volumes
        let catalog = poolOk "reopen catalog" (BlockPool.mountAndOpen namedDisk.Backend)
        let owner = poolOk (name + " open") (BlockPool.openOwner catalog "app/data")
        checkEq (name + " same volume") (BlockLease.volumeId owner) namedId
        checkForeign name owner

    // In the pool but not in the catalog, beside an unindexed digest volume that
    // GC wants to sweep. GC's result is unspecified; the volume must survive.
    let unmarkedDisk, unmarkedStore = newClient 24
    importInto unmarkedStore shared rawShared
    let catalog = poolOk "open catalog" (BlockPool.mountAndOpen unmarkedDisk.Backend)
    poolOk "provision orphan" (BlockPool.provisionDedicated catalog app1.DigestHex 1 1) |> ignore
    let pool = leaseOk "mount pool" (BlockLease.mount unmarkedDisk.Backend)
    let unmarkedId = fill (leaseOk "create unmarked" (BlockLease.createVolume pool 1 1))
    for attempt in [| "first"; "second" |] do
        let name = "unmarked " + attempt
        gcUnreferenced (expectOk (name + " mount") (mountStore unmarkedDisk.Backend)) |> ignore
        let pool = leaseOk "remount pool" (BlockLease.mount unmarkedDisk.Backend)
        checkForeign name (leaseOk (name + " open") (BlockLease.openOwner pool unmarkedId))
testForeignVolumes ()

// ============================================================================
printfn "Packages tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1

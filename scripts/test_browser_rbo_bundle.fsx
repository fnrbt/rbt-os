#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../lib/storage/VfsScope.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../user/packages/packages.fs"

open System
open System.IO
open System.Text
open System.Collections.Generic
open System.Runtime.InteropServices
open Rbo
open ManagedLink
open Packages

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

let expectOk (name: string) (r: PackageResult<'T>) : 'T =
    match r with
    | Ok v -> passed <- passed + 1; v
    | Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Err %A" name e

let expectErr (name: string) (want: PackageError) (r: PackageResult<'T>) =
    match r with
    | Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected Err %A, got %A" name want other

let expectVfsErr (name: string) (want: VfsScope.ScopeError) (r: VfsScope.ScopeResult<'T>) =
    match r with
    | VfsScope.Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected VfsScope.Err %A, got %A" name want other

// ---- Minimal RBTAOTM1 v2 parser for detailed segment / reloc / import audit ----
type ParsedSym =
    { Name: string; Section: string; Offset: int; Size: int; Export: bool; Align: int }
type ParsedTextReloc =
    { Ins: int; Form: byte; Pos: int; Kind: byte; Symbol: string; Addend: int64 }
type ParsedDataReloc =
    { Section: string; Off: int; Symbol: string; Addend: int64 }
type ParsedGcInfo =
    { RawBytes: int; Funcs: int; Safepoints: int; Bitmaps: int; NamesBytes: int }
type ParsedObj =
    { Label: string
      Raw: byte[]
      TextAlign: int; Text: byte[]
      RodataAlign: int; Rodata: byte[]
      DataAlign: int; Data: byte[]
      Syms: ParsedSym[]
      SymMap: Dictionary<string, ParsedSym>
      TextRelocs: ParsedTextReloc[]
      DataRelocs: ParsedDataReloc[]
      Gc: ParsedGcInfo }

let private parseDetailed (label: string) (bytes: byte[]) : ParsedObj =
    use ms = new MemoryStream(bytes)
    use br = new BinaryReader(ms)
    let rdStr () =
        let n = br.ReadInt32()
        Encoding.UTF8.GetString(br.ReadBytes(n))
    let m1 = br.ReadInt32()
    let m2 = br.ReadInt32()
    let ver = br.ReadInt32()
    let _flags = br.ReadInt32()
    let nsec = br.ReadInt32()
    if m1 <> 0x41544252 || m2 <> 0x314D544F || (ver <> 1 && ver <> 2) || nsec <> 3 then
        failwithf "%s: invalid RBTAOTM1 header (m1=%x m2=%x ver=%d nsec=%d)" label m1 m2 ver nsec
    let mutable textA, textB = 1, [||]
    let mutable roA, roB = 1, [||]
    let mutable dataA, dataB = 1, [||]
    for _ = 1 to nsec do
        let name = rdStr ()
        let a = br.ReadInt32()
        let n = br.ReadInt32()
        let data = br.ReadBytes(n)
        match name with
        | ".text" -> textA <- a; textB <- data
        | ".rodata" -> roA <- a; roB <- data
        | ".data" -> dataA <- a; dataB <- data
        | other -> failwithf "%s: unexpected section %s" label other
    let nsym = br.ReadInt32()
    let syms = Array.zeroCreate<ParsedSym> nsym
    let symMap = Dictionary<string, ParsedSym>()
    for i = 0 to nsym - 1 do
        let s =
            { Name = rdStr ()
              Section = rdStr ()
              Offset = br.ReadInt32()
              Size = br.ReadInt32()
              Export = br.ReadByte() = 1uy
              Align = if ver = 2 then br.ReadInt32() else 0 }
        syms.[i] <- s
        symMap.[s.Name] <- s
    let nrel = br.ReadInt32()
    let trels =
        Array.init nrel (fun _ ->
            { Ins = br.ReadInt32()
              Form = br.ReadByte()
              Pos = br.ReadInt32()
              Kind = br.ReadByte()
              Symbol = rdStr ()
              Addend = br.ReadInt64() })
    let ndrel = br.ReadInt32()
    let drels =
        Array.init ndrel (fun _ ->
            { Section = rdStr ()
              Off = br.ReadInt32()
              Symbol = rdStr ()
              Addend = br.ReadInt64() })
    let gcLen = br.ReadInt32()
    let gcPos = ms.Position
    let gc =
        if gcLen = 0 then { RawBytes = 0; Funcs = 0; Safepoints = 0; Bitmaps = 0; NamesBytes = 0 }
        else
            let g1 = br.ReadInt32()
            let g2 = br.ReadInt32()
            let gv = br.ReadInt32()
            if g1 <> 0x47544252 || g2 <> 0x31425443 || gv <> 1 then
                failwithf "%s: invalid RBTGCTB1 header" label
            { RawBytes = gcLen
              Funcs = br.ReadInt32()
              Safepoints = br.ReadInt32()
              Bitmaps = br.ReadInt32()
              NamesBytes = br.ReadInt32() }
    ms.Position <- gcPos + int64 gcLen
    if ms.Position <> int64 bytes.Length then
        failwithf "%s: %d trailing bytes" label (int64 bytes.Length - ms.Position)
    { Label = label; Raw = bytes
      TextAlign = textA; Text = textB
      RodataAlign = roA; Rodata = roB
      DataAlign = dataA; Data = dataB
      Syms = syms; SymMap = symMap
      TextRelocs = trels; DataRelocs = drels
      Gc = gc }

// ---- CLI args ----
let argv = fsi.CommandLineArgs
let outDir = if argv.Length > 1 then argv.[1] else "/tmp/browser-rbo-out"
let alias = "__managed_v1_browser_host"
let guestPath = Path.Combine(outDir, "browser-host.rbo")
let stubsPath = Path.Combine(outDir, "browser-host.stubs.rbo")
let runtimePath = Path.Combine(outDir, "browser-host.runtime.rbo")

printfn "=== 1. Load compiled 40-file browser host .rbo bundle ==="
check "guest .rbo exists" (File.Exists guestPath)
check "stubs .rbo exists" (File.Exists stubsPath)
check "runtime .rbo exists" (File.Exists runtimePath)
let guestBytes = File.ReadAllBytes guestPath
let stubsBytes = File.ReadAllBytes stubsPath
let runtimeBytes = File.ReadAllBytes runtimePath
let totalBundleBytes = guestBytes.Length + stubsBytes.Length + runtimeBytes.Length

let guestObj = parseDetailed "browser-host.rbo" guestBytes
let stubsObj = parseDetailed "browser-host.stubs.rbo" stubsBytes
let runtimeObj = parseDetailed "browser-host.runtime.rbo" runtimeBytes

printfn "  %-28s %9d B | .text=%7d .rodata=%6d .data=%4d | syms=%4d treloc=%4d dreloc=%3d | gc=%d funcs / %d pts / %d bms"
    guestObj.Label guestBytes.Length guestObj.Text.Length guestObj.Rodata.Length guestObj.Data.Length
    guestObj.Syms.Length guestObj.TextRelocs.Length guestObj.DataRelocs.Length
    guestObj.Gc.Funcs guestObj.Gc.Safepoints guestObj.Gc.Bitmaps
printfn "  %-28s %9d B | .text=%7d .rodata=%6d .data=%4d | syms=%4d treloc=%4d dreloc=%3d | gc=%d funcs / %d pts / %d bms"
    stubsObj.Label stubsBytes.Length stubsObj.Text.Length stubsObj.Rodata.Length stubsObj.Data.Length
    stubsObj.Syms.Length stubsObj.TextRelocs.Length stubsObj.DataRelocs.Length
    stubsObj.Gc.Funcs stubsObj.Gc.Safepoints stubsObj.Gc.Bitmaps
printfn "  %-28s %9d B | .text=%7d .rodata=%6d .data=%4d | syms=%4d treloc=%4d dreloc=%3d | gc=%d funcs / %d pts / %d bms"
    runtimeObj.Label runtimeBytes.Length runtimeObj.Text.Length runtimeObj.Rodata.Length runtimeObj.Data.Length
    runtimeObj.Syms.Length runtimeObj.TextRelocs.Length runtimeObj.DataRelocs.Length
    runtimeObj.Gc.Funcs runtimeObj.Gc.Safepoints runtimeObj.Gc.Bitmaps
printfn "  TOTAL BUNDLE SIZE:           %9d B (%.2f MiB)" totalBundleBytes (float totalBundleBytes / 1048576.0)
printfn "  SHA-256 guest:               %s" (sha256Hex guestBytes)
printfn "  SHA-256 stubs:               %s" (sha256Hex stubsBytes)
printfn "  SHA-256 runtime:             %s" (sha256Hex runtimeBytes)

// ============================================================================
printfn "\n=== 2. Stage into Packages/1 as TrustedManagedRbo + closure & gate checks ==="
// 2048 * 4 KiB = 8 MiB RAM backend (plenty for 3.3 MiB bundle + untrusted twin).
let disk = BlockLease.createRamBackend 2048
let store = expectOk "createStore" (createStore disk 8)

let st = expectOk "beginStage browser-host" (beginStage store "browser-host" "0.1.0" TrustedManagedRbo [||] [| "browser-host.rbo" |])
ignore (expectOk "addAsset browser-host.rbo" (addAsset st "browser-host.rbo" guestBytes))
ignore (expectOk "addAsset browser-host.stubs.rbo" (addAsset st "browser-host.stubs.rbo" stubsBytes))
ignore (expectOk "addAsset browser-host.runtime.rbo" (addAsset st "browser-host.runtime.rbo" runtimeBytes))
let pkgRef = expectOk "commitStage browser-host" (commitStage st)
checkEq "digest length 64" pkgRef.DigestHex.Length 64
printfn "  Packages/1 ref: %s@%s sha256=%s" pkgRef.Name pkgRef.Version pkgRef.DigestHex

// Stage an UntrustedArtifact carrying the same .rbo to confirm native provenance gate blocks it.
let stUntrusted = expectOk "beginStage untrusted" (beginStage store "browser-untrusted" "0.1.0" UntrustedArtifact [||] [| "browser-host.rbo" |])
ignore (expectOk "addAsset untrusted rbo" (addAsset stUntrusted "browser-host.rbo" guestBytes))
let untrustedRef = expectOk "commitStage untrusted" (commitStage stUntrusted)

// Bind profile closure and remount from backend to prove persistence round-trip.
let bindGen = expectOk "bindProfile browser-os" (bindProfile store "browser-os" [| pkgRef; untrustedRef |])
check "bindGen >= 1" (bindGen >= 1L)
let mounted = expectOk "mountStore" (mountStore disk)
let grant = expectOk "delegateClosure browser-os" (delegateClosure mounted "browser-os")

// Read-only VFS projection check
let view = expectOk "resolve browser-host" (resolve grant "browser-host")
let man = expectOk "manifest browser-host" (manifest view)
checkEq "manifest provenance" man.Provenance TrustedManagedRbo
checkEq "manifest asset count" man.Assets.Length 3
let vfsProv = VfsScope.createProvider (asReadOnlyVfs view)
let vfsGrant =
    match VfsScope.issueRootGrant vfsProv 7L "" VfsScope.ReadOnly 1048576L 100 with
    | VfsScope.Ok g -> g
    | VfsScope.Err e -> failwithf "issueRootGrant failed: %A" e
expectVfsErr "read-only VFS rejects write" VfsScope.Denied (VfsScope.write vfsGrant "tamper.rbo" [| 1uy |])
expectVfsErr "read-only VFS rejects delete" VfsScope.Denied (VfsScope.delete vfsGrant "browser-host.rbo")
expectVfsErr "read-only VFS rejects mkdir" VfsScope.Denied (VfsScope.mkdir vfsGrant "evil")

// Provenance gate rejects UntrustedArtifact before reaching ManagedLink
let untrustedView = expectOk "resolve browser-untrusted" (resolve grant "browser-untrusted")
expectErr "requireTrustedRbo rejects UntrustedArtifact" UntrustedForNative (requireTrustedRbo untrustedView "browser-host.rbo")

// Resolve all 3 objects strictly through Packages.requireTrustedRbo
let loadedGuest = expectOk "requireTrustedRbo guest" (requireTrustedRbo view "browser-host.rbo")
let loadedStubs = expectOk "requireTrustedRbo stubs" (requireTrustedRbo view "browser-host.stubs.rbo")
let loadedRuntime = expectOk "requireTrustedRbo runtime" (requireTrustedRbo view "browser-host.runtime.rbo")
checkEq "loaded guest byte-identical" loadedGuest guestBytes
checkEq "loaded stubs byte-identical" loadedStubs stubsBytes
checkEq "loaded runtime byte-identical" loadedRuntime runtimeBytes

// ============================================================================
printfn "\n=== 3. ManagedLink.prepareBundle verification ==="
let inputs = [| loadedGuest; loadedStubs; loadedRuntime |]
let aliases = [| alias |]
let plan =
    match ManagedLink.prepareBundle ManagedLink.defaultBundleSpec aliases inputs with
    | Some p -> passed <- passed + 1; p
    | None ->
        failed <- failed + 1
        failwith "FAIL: ManagedLink.prepareBundle returned None"

let lay = plan.Layout
let expectedSlots = guestObj.Data.Length / 8 - 1
let expectedLitLen = guestObj.Rodata.Length - 8
checkEq "AllowCrossGuestCalls" plan.AllowCrossGuestCalls true
checkEq "TableOffsets" lay.TableOffsets [| 0 |]
checkEq "SlotCounts" lay.SlotCounts [| expectedSlots |]
checkEq "LiteralOffsets" lay.LiteralOffsets [| 0 |]
checkEq "LiteralSize" lay.LiteralSize expectedLitLen
check "Entry inside stubs.text" (lay.Entry >= lay.Ranges.[1].Text && lay.Entry < lay.Ranges.[1].Text + lay.Ranges.[1].Length)
check "Initializer inside guest.text" (lay.Initializers.[0] >= lay.Ranges.[0].Text && lay.Initializers.[0] < lay.Ranges.[0].Text + lay.Ranges.[0].Length)
check "Image size page-aligned" (lay.Size % 4096 = 0)
check "Guest GC map non-zero" (lay.Ranges.[0].Map > 0)
check "Runtime GC map non-zero" (lay.Ranges.[2].Map > 0)

printfn "  Layout.Size:      %d B (%.2f MiB, 4KiB-aligned)" lay.Size (float lay.Size / 1048576.0)
printfn "  Guest  .text:     off=0x%X len=%d" lay.Ranges.[0].Text lay.Ranges.[0].Length
printfn "  Guest  .rodata:   off=0x%X len=%d (Literals=0x%X LiteralSize=%d)" lay.Ranges.[0].Rodata guestObj.Rodata.Length lay.Literals lay.LiteralSize
printfn "  Guest  GC map:    off=0x%X len=%d" lay.Ranges.[0].Map guestObj.Gc.RawBytes
printfn "  Table  functable: off=0x%X slots=%d bytes=%d" lay.Table lay.SlotCounts.[0] (lay.SlotCounts.[0] * 8)
printfn "  Stubs  .text:     off=0x%X len=%d (Entry=0x%X)" lay.Ranges.[1].Text lay.Ranges.[1].Length lay.Entry
printfn "  Runtime .text:    off=0x%X len=%d" lay.Ranges.[2].Text lay.Ranges.[2].Length
printfn "  Initializer[0]:   off=0x%X" lay.Initializers.[0]

// Verify non-overlapping ranges across guest/stubs/runtime text, functable, literals, and GC maps
let intervals =
    [ ("guest.text", lay.Ranges.[0].Text, lay.Ranges.[0].Length)
      ("stubs.text", lay.Ranges.[1].Text, lay.Ranges.[1].Length)
      ("runtime.text", lay.Ranges.[2].Text, lay.Ranges.[2].Length)
      ("functable", lay.Table, lay.SlotCounts.[0] * 8)
      ("literals", lay.Literals - 8, 8 + lay.LiteralSize)
      ("guest.gc", lay.Ranges.[0].Map, guestObj.Gc.RawBytes)
      ("runtime.gc", lay.Ranges.[2].Map, runtimeObj.Gc.RawBytes) ]
    |> List.sortBy (fun (_, s, _) -> s)
let mutable overlapOk = true
for i = 0 to intervals.Length - 2 do
    let (n1, s1, l1) = intervals.[i]
    let (n2, s2, _) = intervals.[i + 1]
    if s1 + l1 > s2 then
        overlapOk <- false
        eprintfn "FAIL: overlap %s [0x%X..0x%X) vs %s [0x%X..)" n1 s1 (s1 + l1) n2 s2
check "all layout regions disjoint" overlapOk

// ============================================================================
printfn "\n=== 4. Full relocation & unresolved-import audit ==="
let allObjs = [| guestObj; stubsObj; runtimeObj |]
let unresolved = SortedDictionary<string, ResizeArray<string>>()
let mutable resolvedLocal = 0
let mutable resolvedFunctable = 0
let mutable resolvedToStubs = 0
let mutable resolvedToRuntime = 0
let resolvedRuntimeSyms = SortedSet<string>()
let resolvedStubsSyms = SortedSet<string>()

for obj in allObjs do
    for r in obj.TextRelocs do
        if r.Symbol = "__rbt_functable" then
            resolvedFunctable <- resolvedFunctable + 1
        elif obj.SymMap.ContainsKey r.Symbol then
            resolvedLocal <- resolvedLocal + 1
        elif stubsObj.SymMap.ContainsKey r.Symbol && stubsObj.SymMap.[r.Symbol].Export then
            resolvedToStubs <- resolvedToStubs + 1
            resolvedStubsSyms.Add(r.Symbol) |> ignore
        elif runtimeObj.SymMap.ContainsKey r.Symbol && runtimeObj.SymMap.[r.Symbol].Export then
            resolvedToRuntime <- resolvedToRuntime + 1
            resolvedRuntimeSyms.Add(r.Symbol) |> ignore
        else
            let ok, lst = unresolved.TryGetValue(r.Symbol)
            if ok then lst.Add(obj.Label)
            else
                let nl = ResizeArray<string>()
                nl.Add(obj.Label)
                unresolved.[r.Symbol] <- nl

let mutable dataResolved = 0
let mutable dataUnresolved = 0
for obj in allObjs do
    for d in obj.DataRelocs do
        if obj.SymMap.ContainsKey d.Symbol then dataResolved <- dataResolved + 1
        else dataUnresolved <- dataUnresolved + 1

checkEq "all data relocs local" dataUnresolved 0
checkEq "guest data reloc count = SlotCounts.[0]" dataResolved expectedSlots
printfn "  Text relocs: local=%d __rbt_functable=%d ->stubs=%d ->runtime=%d unresolved=%d"
    resolvedLocal resolvedFunctable resolvedToStubs resolvedToRuntime (unresolved.Values |> Seq.sumBy (fun l -> l.Count))
printfn "  Data relocs: local=%d unresolved=%d" dataResolved dataUnresolved
printfn "  Resolved via stubs (%d distinct): %s" resolvedStubsSyms.Count (String.concat ", " resolvedStubsSyms)
printfn "  Resolved via runtime (%d distinct): %s" resolvedRuntimeSyms.Count (String.concat ", " resolvedRuntimeSyms)
printfn "  UNRESOLVED IMPORT SURFACE (%d distinct symbol(s)):" unresolved.Count
for kv in unresolved do
    let byObj = kv.Value |> Seq.countBy id |> Seq.map (fun (o, c) -> sprintf "%s:%d" o c) |> String.concat ", "
    printfn "    - %s (%d ref(s): %s)" kv.Key kv.Value.Count byObj

checkEq "zero unresolved imports" unresolved.Count 0

// ============================================================================
printfn "\n=== 5. Verify direct ManagedLink.link on unmodified Packages/1 bundle ==="
let origin = 0x8000400000L
let ptr = Marshal.AllocHGlobal(lay.Size)
try
    Marshal.Copy(Array.zeroCreate<byte> lay.Size, 0, ptr, lay.Size)
    check "ManagedLink.link succeeds directly (zero shims)" (ManagedLink.link plan origin (int64 ptr))
    // Verify ALL __rbt_functable slots point inside guest .text
    let gStart = origin + int64 lay.Ranges.[0].Text
    let gEnd = gStart + int64 lay.Ranges.[0].Length
    let mutable slotsOk = true
    for k = 0 to lay.SlotCounts.[0] - 1 do
        let target = Marshal.ReadInt64(ptr, lay.Table + k * 8)
        if target < gStart || target >= gEnd then
            slotsOk <- false
            eprintfn "FAIL: functable[%d]=0x%X outside [0x%X, 0x%X)" k target gStart gEnd
    check "all __rbt_functable slots in guest .text" slotsOk
    // Verify .rodata literal payload (head & tail 64 bytes) copied verbatim
    let roOk =
        let mutable ok = true
        let n = min 64 lay.LiteralSize
        for i = 0 to n - 1 do
            if Marshal.ReadByte(ptr, lay.Literals + i) <> guestObj.Rodata.[8 + i] then ok <- false
        for i = lay.LiteralSize - n to lay.LiteralSize - 1 do
            if Marshal.ReadByte(ptr, lay.Literals + i) <> guestObj.Rodata.[8 + i] then ok <- false
        ok
    check ".rodata literal payload head/tail exact" roOk
    // Verify guest RBTGCTB1 GC table header landed intact
    checkEq "guest GC map magic RBTG" (Marshal.ReadInt32(ptr, lay.Ranges.[0].Map)) 0x47544252
    checkEq "guest GC map magic CTB1" (Marshal.ReadInt32(ptr, lay.Ranges.[0].Map + 4)) 0x31425443
    checkEq "guest GC map funcs" (Marshal.ReadInt32(ptr, lay.Ranges.[0].Map + 12)) guestObj.Gc.Funcs
    checkEq "guest GC map safepoints" (Marshal.ReadInt32(ptr, lay.Ranges.[0].Map + 16)) guestObj.Gc.Safepoints
    // Verify runtime RBTGCTB1 GC table header landed intact
    checkEq "runtime GC map magic RBTG" (Marshal.ReadInt32(ptr, lay.Ranges.[2].Map)) 0x47544252
    checkEq "runtime GC map magic CTB1" (Marshal.ReadInt32(ptr, lay.Ranges.[2].Map + 4)) 0x31425443
    checkEq "runtime GC map funcs" (Marshal.ReadInt32(ptr, lay.Ranges.[2].Map + 12)) runtimeObj.Gc.Funcs
    checkEq "runtime GC map safepoints" (Marshal.ReadInt32(ptr, lay.Ranges.[2].Map + 16)) runtimeObj.Gc.Safepoints
finally
    Marshal.FreeHGlobal(ptr)

// ============================================================================
printfn "\n=== 6. Revoke Packages/1 grant ==="
revokeProfileGrants mounted "browser-os"
expectErr "revoked grant denied" Revoked (resolve grant "browser-host")
expectErr "revoked view denied" Revoked (requireTrustedRbo view "browser-host.rbo")

printfn "\nBrowser RBO bundle tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1

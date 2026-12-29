// Scoped package reads against a real package store, without a guest.
//
// Service, client and payloads over the local exchange:
//   dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/test_generation_packages.fsx
//
// Also run the same suite through the generated codecs and Wire.Frame, with
// separate buffer tables on each side. From the repository root:
//   dotnet "$(tools/build/b path protocolgen)" --out .cache/package-read lib/protocols/PackageRead.protocol.fs
//   dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST --define:PACKAGE_READ_CODECS scripts/test_generation_packages.fsx

#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../lib/storage/VfsScope.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../user/packages/packages.fs"
#load "../lib/protocols/Wire.fs"
#if PACKAGE_READ_CODECS
#load "../.cache/package-read/PackageRead.protocol.g.fs"
#else
#load "../lib/protocols/PackageRead.protocol.fs"
#endif
#load "../user/packages/GenerationPackages.fs"

open System
open System.Collections.Generic
open System.Text

module P = Packages
module G = GenerationPackages

let mutable passed = 0
let mutable failed = 0

let check (name: string) (ok: bool) =
    if ok then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

let stored (name: string) (r: P.PackageResult<'T>) : 'T =
    match r with
    | P.Ok v -> v
    | P.Err e -> failwithf "%s: store returned %A" name e

let expectOk (name: string) (r: G.ReadResult<'T>) : 'T =
    match r with
    | G.Ok v ->
        passed <- passed + 1
        v
    | G.Err e -> failwithf "FAIL: %s expected Ok, got %A" name e

let expectErr (name: string) (want: G.ReadError) (r: G.ReadResult<'T>) =
    match r with
    | G.Err e when e = want -> passed <- passed + 1
    | G.Err e ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected %A, got %A" name want e
    | G.Ok _ ->
        failed <- failed + 1
        eprintfn "FAIL: %s expected %A, got Ok" name want

let ascii (s: string) = Encoding.ASCII.GetBytes s

// The largest buffer a link carries, stated independently of the service.
let linkLimit = 61440

/// One side's buffers. Unknown handles, double releases and buffers that no
/// link would carry are test failures.
type Table() =
    let live = Dictionary<int, byte[]>()
    let mutable next = 1
    member _.Live = live.Count
    member _.Add(bytes: byte[]) : Wire.SharedBuffer =
        if bytes.Length < 1 || bytes.Length > linkLimit then failwithf "buffer of %d bytes" bytes.Length
        let id = next
        next <- next + 1
        live.[id] <- Array.copy bytes
        Wire.wrapBuffer id
    member _.Get(buffer: Wire.SharedBuffer) : byte[] = Array.copy live.[Wire.handle buffer]
    member _.Release(buffer: Wire.SharedBuffer) =
        if not (live.Remove(Wire.handle buffer)) then failwith "released an unowned buffer"
    member this.Buffers : G.Buffers =
        { Read = fun buffer length ->
              match live.TryGetValue(Wire.handle buffer) with
              | true, bytes when bytes.Length = length -> Some (Array.copy bytes)
              | _ -> None
          Create = fun bytes -> Some (this.Add bytes)
          Release = fun buffer -> this.Release buffer }

// ---------------------------------------------------------------------------
// Store fixture
// ---------------------------------------------------------------------------

let mutable blockReads = 0
let ram = BlockLease.createRamBackend 1024
let backend : BlockLease.BlockBackend =
    { ram with
        ReadBlock = fun block dst off ->
            blockReads <- blockReads + 1
            ram.ReadBlock block dst off }
let store = stored "createStore" (P.createStore backend 16)

let publish name version deps entrypoints (assets: (string * byte[]) list) : P.PackageRef =
    let stage = stored "beginStage" (P.beginStage store name version P.UntrustedArtifact deps entrypoints)
    for path, data in assets do stored "addAsset" (P.addAsset stage path data)
    stored "commitStage" (P.commitStage stage)

let large = Array.init 150000 (fun i -> byte ((i * 17 + (i >>> 8) * 13) &&& 0xFF))
let core = publish "core" "1.0.0" [||] [||] [ "lib/core", ascii "core"; "lib/private", ascii "private" ]
let secret = publish "secret" "1.0.0" [||] [||] [ "key", ascii "secret" ]
let appAssets =
    [ "bin/app", ascii "application"
      "bin/debug", ascii "debugger"
      "data/empty", [||]
      "data/large.bin", large ]
let entrypoints = [| "bin/app"; "bin/debug" |]
let oldApp = publish "app" "1.0.0" [| core |] entrypoints appAssets
let app = publish "app" "2.0.0" [| core; secret |] entrypoints appAssets

let bind profile =
    stored "bindProfile" (P.bindProfile store profile [| core; secret; app |]) |> ignore
    stored "delegateClosure" (P.delegateClosure store profile)

let scope package paths : G.PackageScope = { Package = package; Paths = paths }
let appPaths = [| "data/large.bin"; "bin/app"; "data/empty" |]
let scopes () = [| scope app (Array.copy appPaths); scope core [| "lib/core" |] |]
let limit = 1 <<< 20

// ---------------------------------------------------------------------------
printfn "=== 1. Attenuation at creation ==="
let setupTable = Table()
let setupGrant = bind "setup"
let create requested maxBytes = G.createServer setupGrant requested maxBytes setupTable.Buffers
expectErr "empty scope" G.Malformed (create [||] limit)
expectErr "negative asset limit" G.Malformed (create (scopes ()) -1)
expectErr "duplicate package" G.Malformed (create [| scope app [||]; scope app [||] |] limit)
expectErr "malformed ref" G.Malformed (create [| scope { app with DigestHex = "00" } [||] |] limit)
expectErr "version outside closure" G.Denied (create [| scope oldApp [||] |] limit)
expectErr "wrong version" G.Denied (create [| scope { app with Version = "9" } [||] |] limit)
expectErr "wrong digest" G.Denied (create [| scope { app with DigestHex = String('0', 64) } [||] |] limit)
expectErr "package outside closure" G.Denied (create [| scope { app with Name = "absent" } [||] |] limit)
expectErr "missing asset" G.Denied (create [| scope app [| "bin/none" |] |] limit)
expectErr "null asset path" G.Malformed (create [| scope app [| null |] |] limit)
expectErr "duplicate asset path" G.Malformed (create [| scope app [| "bin/app"; "bin/app" |] |] limit)
expectErr "asset over limit" G.Exhausted (create (scopes ()) (large.Length - 1))
create (scopes ()) large.Length |> expectOk "asset at limit" |> ignore

// Each asset takes 250 bytes of path and 6 of header: 239 fit in one buffer.
let widePaths = Array.init 240 (fun i -> sprintf "%03d/%s" i (String('p', 246)))
let wide = publish "wide" "1" [||] [||] [ for path in widePaths -> path, [||] ]
stored "bind wide" (P.bindProfile store "wide" [| wide |]) |> ignore
let wideGrant = stored "delegate wide" (P.delegateClosure store "wide")
let createWide count =
    G.createServer wideGrant [| scope wide (Array.sub widePaths 0 count) |] limit setupTable.Buffers
expectErr "metadata over one buffer" G.Exhausted (createWide 240)
let wideServer = expectOk "metadata within one buffer" (createWide 239)
let wideClient = G.createClient setupTable.Buffers (G.localExchange wideServer)
let wideView = expectOk "large manifest" (G.manifest wideClient wide)
checkEq "large manifest assets" wideView.Assets.Length 239
checkEq "large manifest released" setupTable.Live 0

P.revokeProfileGrants store "setup"
expectErr "stale grant" G.Revoked (create (scopes ()) limit)

// ---------------------------------------------------------------------------
/// The same assertions for every transport. `leaks` counts all live buffers.
let suite (label: string) (connect: G.Server -> G.Client) (serverTable: Table) (leaks: unit -> int) =
    printfn "=== Client and service: %s ===" label
    let name text = label + ": " + text
    let profile = "generation-" + label
    let grant = bind profile
    let requested = scopes ()
    let server = expectOk (name "createServer") (G.createServer grant requested limit serverTable.Buffers)
    // The scope was copied: widening the caller's arrays grants nothing.
    requested.[0].Paths.[0] <- "bin/debug"
    requested.[1] <- scope secret [| "key" |]
    let client = connect server

    checkEq (name "resolve app") (G.resolve client "app") (G.Ok app)
    checkEq (name "resolve core") (G.resolve client "core") (G.Ok core)
    expectErr (name "resolve hidden closure member") G.Denied (G.resolve client "secret")
    expectErr (name "resolve absent package") G.Denied (G.resolve client "absent")
    for bad in [ null; ""; ".."; "a/b"; "app "; "\u0161pp"; String('a', 65); app.DigestHex + "0" ] do
        expectErr (name (sprintf "resolve malformed %A" bad)) G.Malformed (G.resolve client bad)
    expectErr (name "no digest lookup") G.Denied (G.resolve client app.DigestHex)

    let described = expectOk (name "manifest") (G.manifest client app)
    checkEq (name "manifest ref") described.Ref app
    checkEq (name "manifest assets") (described.Assets |> Array.map (fun a -> a.Path, a.Size))
        [| "bin/app", 11; "data/empty", 0; "data/large.bin", large.Length |]
    checkEq (name "manifest entrypoints") described.Entrypoints [| "bin/app" |]
    checkEq (name "manifest dependencies") described.Dependencies [| core |]
    let coreView = expectOk (name "core manifest") (G.manifest client core)
    checkEq (name "core assets") (coreView.Assets |> Array.map (fun a -> a.Path)) [| "lib/core" |]

    let foreign =
        [ "old version", oldApp
          "hidden package", secret
          "wrong version", { app with Version = "2.0.1" }
          "wrong digest", { app with DigestHex = core.DigestHex }
          "wrong name", { app with Name = "core" } ]
    for what, package in foreign do
        expectErr (name ("manifest " + what)) G.Denied (G.manifest client package)
        expectErr (name ("read " + what)) G.Denied (G.read client package "bin/app" 0L 1)
    expectErr (name "uppercase digest") G.Malformed (G.manifest client { app with DigestHex = String('A', 64) })

    checkEq (name "read small") (G.read client app "bin/app" 0L G.MaxReadBytes) (G.Ok (ascii "application"))
    checkEq (name "read range") (G.read client app "bin/app" 3L 4) (G.Ok (ascii "lica"))
    checkEq (name "read empty asset") (G.read client app "data/empty" 0L 1) (G.Ok [||])
    expectErr (name "past empty asset") G.OutOfRange (G.read client app "data/empty" 1L 1)
    expectErr (name "existing but hidden path") G.Denied (G.read client app "bin/debug" 0L 1)
    expectErr (name "absent path") G.Denied (G.read client app "bin/none" 0L 1)
    expectErr (name "path from another package") G.Denied (G.read client core "bin/app" 0L 1)
    for bad in [ null; ""; "/bin/app"; "bin/app/"; "bin//app"; "bin/../bin/app"; "./bin/app"; "bin\\app"
                 "bin/app\u0000"; "bin/\u0161pp"; String('x', 256); String.replicate 33 "d/" + "d"; String('x', 1025) ] do
        expectErr (name (sprintf "malformed path %A" bad)) G.Malformed (G.read client app bad 0L 1)
    for offset, count in [ -1L, 1; Int64.MinValue, 1; 0L, 0; 0L, -1; 0L, Int32.MinValue; 0L, G.MaxReadBytes + 1; 0L, Int32.MaxValue ] do
        expectErr (name (sprintf "bad range %d+%d" offset count)) G.Malformed (G.read client app "bin/app" offset count)
    for offset in [ 12L; 0x100000000L; Int64.MaxValue ] do
        expectErr (name (sprintf "offset %d" offset)) G.OutOfRange (G.read client app "bin/app" offset G.MaxReadBytes)

    checkEq (name "read limit") G.MaxReadBytes linkLimit
    checkEq (name "largest read") (G.read client app "data/large.bin" 1L linkLimit) (G.Ok (Array.sub large 1 linkLimit))
    checkEq (name "evict large asset") (G.read client app "bin/app" 0L 1) (G.Ok (ascii "a"))

    // Only the first chunk may touch the disk.
    let chunk = 40000
    let before = blockReads
    let first = expectOk (name "first chunk") (G.read client app "data/large.bin" 0L chunk)
    check (name "first chunk loads the asset") (blockReads > before)
    let loaded = blockReads
    let parts = ResizeArray<byte[]>([ Array.copy first ])
    // A client that scribbles over its result must not reach the cache.
    Array.fill first 0 first.Length 0uy
    let mutable offset = int64 chunk
    let mutable reading = true
    while reading do
        let part = expectOk (name "next chunk") (G.read client app "data/large.bin" offset chunk)
        if part.Length = 0 then reading <- false
        else
            parts.Add part
            offset <- offset + int64 part.Length
    check (name "chunked asset") (Array.concat parts = large)
    checkEq (name "first chunk unchanged") (G.read client app "data/large.bin" 0L chunk) (G.Ok (Array.sub large 0 chunk))
    checkEq (name "cached chunks read no blocks") blockReads loaded
    checkEq (name "switching assets") (G.read client core "lib/core" 0L 100) (G.Ok (ascii "core"))
    checkEq (name "switching back") (G.read client app "data/large.bin" 149999L 100) (G.Ok [| large.[149999] |])

    // Another profile over the same store has an independent lifetime.
    let otherProfile = profile + "-other"
    let other = expectOk (name "second server") (G.createServer (bind otherProfile) (scopes ()) limit serverTable.Buffers)
    let otherClient = connect other
    P.revokeProfileGrants store profile
    let revokedAt = blockReads
    expectErr (name "cached asset after revocation") G.Revoked (G.read client app "data/large.bin" 0L 1)
    expectErr (name "end of asset after revocation") G.Revoked (G.read client app "data/empty" 0L 1)
    expectErr (name "manifest after revocation") G.Revoked (G.manifest client app)
    expectErr (name "resolve after revocation") G.Revoked (G.resolve client "app")
    checkEq (name "revoked calls read no blocks") blockReads revokedAt
    checkEq (name "other profile survives") (G.read otherClient app "bin/app" 0L 3) (G.Ok (ascii "app"))
    G.closeServer other
    expectErr (name "closed server") G.Revoked (G.read otherClient app "bin/app" 0L 3)
    checkEq (name "no leaked buffers") (leaks ()) 0

let shared = Table()
suite "local" (fun server -> G.createClient shared.Buffers (G.localExchange server)) shared (fun () -> shared.Live)

#if PACKAGE_READ_CODECS
let near = Table()
let far = Table()

/// Deliver a copy with its own reference, as a process or VM transport does.
let deliver (source: Table) (target: Table) (frame: Wire.Frame) : Wire.Frame =
    let copy = Wire.create (Wire.abi frame) (Wire.id frame) (Wire.count frame)
    for i = 0 to Wire.count frame - 1 do Wire.put copy i (Wire.word frame i)
    if Wire.kind frame = 1 then Wire.attachBuffer copy (target.Add(source.Get(Wire.buffer frame)))
    copy

let discard (table: Table) (frame: Wire.Frame) =
    match Wire.detach frame with
    | Wire.Shared buffer -> table.Release buffer
    | _ -> ()

let transport (server: G.Server) : Wire.Transport =
    { Send = fun _ -> false
      Request = fun frame ->
          match G.serveFrame server (discard far) (deliver near far frame) with
          | None -> None
          | Some reply ->
              let received = deliver far near reply
              discard far reply
              Some received
      Discard = discard near }

suite "frame" (fun server -> G.createClient near.Buffers (G.frameExchange (transport server))) far (fun () -> near.Live + far.Live)

let frameServer =
    G.createServer (bind "malformed-frame") (scopes ()) limit far.Buffers |> expectOk "frame server"
let foreignFrame = Wire.create 123L 1 1
Wire.attachBuffer foreignFrame (far.Add(ascii "app"))
check "foreign ABI rejected" ((G.serveFrame frameServer (discard far) foreignFrame).IsNone)
checkEq "foreign attachment released" far.Live 0
let badReply : Wire.Transport =
    { Send = fun _ -> false
      Request = fun _ ->
          let frame = Wire.create 123L 1 1
          Wire.attachBuffer frame (near.Add(ascii "app"))
          Some frame
      Discard = discard near }
expectErr "foreign reply" G.Disconnected (G.resolve (G.createClient near.Buffers (G.frameExchange badReply)) "app")
checkEq "foreign reply released" near.Live 0
#endif

// ---------------------------------------------------------------------------
printfn "=== Hostile requests, bypassing the client's checks ==="
let raw = Table()
let rawGrant = bind "raw"
let rawServer = G.createServer rawGrant (scopes ()) limit raw.Buffers |> expectOk "raw server"

let ask (payload: byte[]) (request: Wire.SharedBuffer -> PackageRead.Request) =
    let buffer = raw.Add payload
    let response = G.handle rawServer (request buffer)
    raw.Release buffer
    response

let refBytes (r: P.PackageRef) =
    Array.concat [ [| byte r.Name.Length; byte r.Version.Length |]; ascii (r.Name + r.Version + r.DigestHex) ]
let target (r: P.PackageRef) (path: string) =
    Array.concat [ refBytes r; [| byte path.Length; byte (path.Length >>> 8) |]; ascii path ]
let edit (index: int) (value: byte) (bytes: byte[]) =
    let copy = Array.copy bytes
    copy.[index] <- value
    copy
let malformed = PackageRead.Failed 1
let askManifest payload = ask payload (fun b -> PackageRead.Manifest (payload.Length, b))
let askRead payload offset count = ask payload (fun b -> PackageRead.Read (payload.Length, offset, count, b))

let good = target app "bin/app"
match askRead good 0L 3 with
| PackageRead.Contents (3, buffer) ->
    checkEq "raw read" (raw.Get buffer) (ascii "app")
    raw.Release buffer
| other -> check (sprintf "raw read returned %A" other) false

for length in [ Int32.MinValue; -1; 0; 2; 4; Int32.MaxValue ] do
    checkEq (sprintf "claimed length %d" length) (ask (ascii "app") (fun b -> PackageRead.Resolve (length, b))) malformed
let reference = refBytes app
for what, payload in
    [ "truncated", Array.sub reference 0 (reference.Length - 1)
      "header only", [| 3uy |]
      "trailing byte", Array.append reference [| 0uy |]
      "overlong name", edit 0 255uy reference
      "empty version", edit 1 0uy reference
      "non-ASCII name", edit 2 0xE9uy reference
      "uppercase digest", edit (reference.Length - 1) (byte 'A') reference ] do
    checkEq ("manifest " + what) (askManifest payload) malformed
let pathLength = reference.Length
for what, payload in
    [ "no path", reference
      "short path length", edit pathLength 6uy good
      "long path length", edit pathLength 8uy good
      "huge path length", edit (pathLength + 1) 255uy good
      "traversal", target app "bin/../bin/app"
      "NUL in path", edit (good.Length - 1) 0uy good
      "trailing byte", Array.append good [| 0uy |] ] do
    checkEq ("read " + what) (askRead payload 0L 1) malformed
for offset, count in [ -1L, 1; Int64.MinValue, Int32.MaxValue; 0L, 0; 0L, Int32.MinValue; 0L, Int32.MaxValue; Int64.MaxValue, Int32.MaxValue ] do
    checkEq (sprintf "raw range %d+%d" offset count) (askRead good offset count) malformed
checkEq "raw offset overflow" (askRead good Int64.MaxValue G.MaxReadBytes) (PackageRead.Failed 4)
checkEq "raw end of asset" (askRead good 11L 1) PackageRead.EndOfAsset

let starved =
    G.createServer rawGrant (scopes ()) limit { raw.Buffers with Create = fun _ -> None } |> expectOk "starved server"
let starvedClient = G.createClient raw.Buffers (G.localExchange starved)
expectErr "reply allocation failure" G.Exhausted (G.read starvedClient app "bin/app" 0L 1)
checkEq "raw buffers released" raw.Live 0

// ---------------------------------------------------------------------------
printfn "=== Hostile replies ==="
let reply (response: unit -> PackageRead.Response option) = G.createClient raw.Buffers (fun _ -> response ())
let sending (wrap: int * Wire.SharedBuffer -> PackageRead.Response) (payload: byte[]) =
    reply (fun () -> Some (wrap (payload.Length, raw.Add payload)))
expectErr "no reply" G.Disconnected (G.resolve (reply (fun () -> None)) "app")
expectErr "unknown status" G.BadReply (G.resolve (reply (fun () -> Some (PackageRead.Failed -7))) "app")
expectErr "reply names another package" G.BadReply (G.resolve (sending PackageRead.Resolved (refBytes core)) "app")
expectErr "reply has trailing data" G.BadReply (G.resolve (sending PackageRead.Resolved (Array.append reference [| 0uy |])) "app")
expectErr "reply of the wrong kind" G.BadReply (G.resolve (sending PackageRead.Contents reference) "app")
expectErr "more bytes than requested" G.BadReply (G.read (sending PackageRead.Contents [| 1uy; 2uy |]) app "bin/app" 0L 1)
let hugeCount = Array.concat [ [| 1uy |]; reference; [| 255uy; 255uy |] ]
expectErr "asset count beyond payload" G.BadReply (G.manifest (sending PackageRead.Described hugeCount) app)
expectErr "truncated metadata" G.BadReply (G.manifest (sending PackageRead.Described [| 1uy |]) app)
checkEq "reply buffers released" raw.Live 0

printfn "Generation package tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1

// Host compatibility tests: storage SHA-256 vs the .NET oracle.
// Run: dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST --exec scripts/test_storage_sha256.fsx
#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/blob.fs"
#load "../lib/storage/VfsScope.fs"
#load "../services/storage/block_pool.fs"
#load "../user/packages/packages.fs"

open System
open System.IO
open System.Security.Cryptography
open System.Text

let mutable passed = 0
let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual <> expected then failwithf "FAIL: %s\n  expected=%A\n  actual=%A" name expected actual
    passed <- passed + 1
let pkgOk (name: string) (r: Packages.PackageResult<'T>) : 'T =
    match r with
    | Packages.Ok v -> v
    | Packages.Err e -> failwithf "FAIL: %s: %A" name e
let blobOk (name: string) (r: Blob.BlobResult<'T>) : 'T =
    match r with
    | Blob.Ok v -> v
    | Blob.Err e -> failwithf "FAIL: %s: %A" name e

let oracle (data: byte[]) : string = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()
let pattern (seed: int) (len: int) : byte[] = Array.init len (fun i -> byte (seed * 41 + i * 17 + (i >>> 8) * 13))
let expectedDigest (data: byte[]) : Blob.BlobResult<Blob.BlobDigest> =
    Blob.Ok { Blob.BlobDigest.Algorithm = "sha256"; Blob.BlobDigest.Hex = oracle data }

/// Digest through Blob.create, recording every (offset, length) requested.
let digestWith (size: int) (readAt: int64 -> int -> Blob.BlobResult<byte[]>) =
    let reads = ResizeArray<int64 * int>()
    let blob =
        Blob.create (int64 size) "" (fun off len ->
            reads.Add((off, len))
            readAt off len)
        |> blobOk "Blob.create"
    let result = Blob.digest blob
    result, reads.ToArray()

let checkStream (name: string) (data: byte[]) =
    let result, reads = digestWith data.Length (fun off len -> Blob.Ok (Array.sub data (int off) len))
    checkEq (name + " digest") result (expectedDigest data)
    let ranges = [| for off in 0 .. 4096 .. data.Length - 1 -> (int64 off, min 4096 (data.Length - off)) |]
    checkEq (name + " read ranges") reads ranges

// 1. One-shot and streamed hashes: empty, padding, block and chunk boundaries, multichunk.
for len in [ 0; 1; 3; 55; 56; 57; 63; 64; 65; 119; 120; 127; 128; 129; 4095; 4096; 4097; 8191; 8192; 8193; 50001 ] do
    let data = pattern len len
    checkEq (sprintf "Blob.sha256Hex %d" len) (Blob.sha256Hex data) (oracle data)
    checkEq (sprintf "Packages.sha256Hex %d" len) (Packages.sha256Hex data) (oracle data)
    checkStream (sprintf "stream %d" len) data

// 2. A bad second chunk fails the digest and stops further reads.
let checkFailure (name: string) (second: int -> Blob.BlobResult<byte[]>) (want: Blob.BlobError) =
    let result, reads =
        digestWith 16384 (fun off len -> if off = 4096L then second len else Blob.Ok (Array.zeroCreate<byte> len))
    checkEq name result (Blob.Err want)
    checkEq (name + " stops") reads [| (0L, 4096); (4096L, 4096) |]
checkFailure "backend failure halfway" (fun _ -> Blob.Err Blob.BackendError) Blob.BackendError
checkFailure "short read" (fun len -> Blob.Ok (Array.zeroCreate<byte> (len - 1))) Blob.Corrupt
checkFailure "empty read" (fun _ -> Blob.Ok (Array.zeroCreate<byte> 0)) Blob.Corrupt

// 3. Package digests match an independently assembled RBTPKG1 encoding.
let canonical (name: string) (version: string) (deps: Packages.PackageRef[]) (eps: string[]) (assets: (string * byte[])[]) : byte[] =
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms) // int32 writes are little-endian
    let bytes (b: byte[]) =
        bw.Write(int32 b.Length)
        bw.Write(b)
    let ascii (s: string) = bytes (Encoding.ASCII.GetBytes s)
    Array.iter ascii [| "RBTPKG1"; name; version |]
    bw.Write(int32 deps.Length)
    for d in deps do
        Array.iter ascii [| d.Name; d.Version; d.DigestHex |]
    bw.Write(int32 eps.Length)
    Array.iter ascii eps
    bw.Write(int32 assets.Length)
    for (path, data) in assets do
        ascii path
        bytes data
    bw.Flush()
    ms.ToArray()

let store = Packages.createStore (BlockLease.createRamBackend 128) 8 |> pkgOk "createStore"
let publish (name: string) (version: string) (deps: Packages.PackageRef[]) (eps: string[]) (assets: (string * byte[])[]) =
    let st = Packages.beginStage store name version Packages.UntrustedArtifact deps eps |> pkgOk "beginStage"
    for (path, data) in assets do
        Packages.addAsset st path data |> pkgOk ("addAsset " + path)
    Packages.commitStage st |> pkgOk ("commitStage " + name)

let bare = publish "bare" "0.1" [||] [||] [||]
checkEq "bare package digest" bare.DigestHex (oracle (canonical "bare" "0.1" [||] [||] [||]))
let libAssets = [| ("lib.bin", pattern 5 100) |]
let lib = publish "lib" "1.0" [||] [||] libAssets
checkEq "lib package digest" lib.DigestHex (oracle (canonical "lib" "1.0" [||] [||] libAssets))

// Already in ordinal order; staged in reverse. Entrypoints keep their declared order.
let sorted = [| ("Z.bin", pattern 1 4097); ("a.bin", pattern 2 65); ("a/empty", [||]); ("bin/main", pattern 3 20001) |]
let eps = [| "bin/main"; "a.bin" |]
let app = publish "app" "2.0" [| lib; bare |] eps (Array.rev sorted)
let encoded = canonical "app" "2.0" [| bare; lib |] eps sorted
checkEq "app package digest" app.DigestHex (oracle encoded)
checkEq "insertion order independent" (publish "app" "2.0" [| bare; lib |] eps sorted) app

// 4. Split input: unaligned encoding, odd-sized source pages, then each stored asset in sorted order.
checkEq "encoding is not chunk aligned" (encoded.Length % 4096 <> 0) true
checkStream "canonical encoding" encoded
let paged =
    Blob.ofPagedReader (int64 encoded.Length) 1000 "" (fun page ->
        let off = int page * 1000
        Blob.Ok (Array.sub encoded off (min 1000 (encoded.Length - off))))
    |> blobOk "ofPagedReader"
checkEq "paged encoding digest" (Blob.digest paged) (expectedDigest encoded)

Packages.bindProfile store "test" [| app |] |> pkgOk "bindProfile" |> ignore
let grant = Packages.delegateClosure store "test" |> pkgOk "delegateClosure"
let view = Packages.resolve grant "app" |> pkgOk "resolve"
let listed = Packages.listAssets view |> pkgOk "listAssets" |> Array.map (fun a -> a.Path)
checkEq "stored asset order" listed (Array.map fst sorted)
for (path, data) in sorted do
    let stored = Packages.openAsset view path |> pkgOk ("openAsset " + path)
    checkEq ("stored bytes " + path) stored data
    checkStream ("stored asset " + path) stored

printfn "Storage SHA-256 tests: %d passed" passed

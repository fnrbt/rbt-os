// Version 1 CowFs media: readable as is, upgraded one root at a time by the
// first write to that root, and never changed through a snapshot.
// Run: dotnet fsi --define:HOST_TEST --exec scripts/storage/test_cow_legacy_recovery.fsx
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/BlockXts.fs" "../../lib/storage/BlockCrypt.fs"
#load "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "cow_fault_device.fsx"

open System
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open CowFaultDevice

// ---- Frozen fixture ----

// A gzipped 1 MiB volume written by the last version 1 lib/storage/CowFs.fs,
// SHA-256 cc30c1b647bacd3b618629e53e4ec647f2d1a141bed887ee99bc1afd24a2babe.
// That source was never committed, so this image cannot be regenerated from
// the repository. Never replace it with the output of a newer CowFs.
let fixture = """
H4sIAAAAAAACA+3dfWDUdR0H8G08jAcBN54fHaKiCKhoWGmp4HPiA6lgZjngBGpsuE0UK3zMrAzzKZ/SSi3DNLUo84EsJcuHNCnN
zEwkNc2HUPFZ137tbrudN7jBHu7u+3r94Th/v9tun91u9/5+v5/fd37/u8+bfviUnQrihsc/flBXV1dQWFAwPnGgsOHDNgUAAABA
rnnk1m5nR/k/Hu8LhqXk/+3lfwAAAMh5l90wcXWU/4vit4uSjhU2+/fmyXebWnXivjVNZxQpJAAAAGSxJy7euXuU/7vEb3dJOlaU
cf7v0qegJM3AQeGcqtk1xggAAACgs625/7S1Uf7vGr/dNelYl4zzf9fW5P9+ac8tqozV1MbmFKb52gAAAMCmuWTPk4+O8n+3+O1u
Sce6Zpz/u7Vf/k//mbvMicUWFqZ5nAAAAMCHPfD03VdE+b97/Hb3pGPdMs7/3VvK/+W15YWpn81YAQAAAHSw6++7atco/xfHbxcn
HSvOOP8XZ0f+75/+7OpY+ZwFsYm1J9UmDiVGOfq2ZsSgpKBv0rlFKZ+qoCI2t3z24rKGL9bLMwsAAIBs8sgOr02L8n+P+O0eScd6
Zpz/e4SR/9Od27WyqrbZ506MmvRv1XhBSf2D//DJjSMw0QOqWFzW8H2XRV/SCAMAAACtcOPziy+I8n/PlMxfV++xfkmJdPSen19y
xR1/f2fYx2ae+J1f/OW1/pMOW3juT//44mbbHzj/7GvveabbVlNnnfb9O598f+TuR5986a/++sagjxxec/7Nf3ql38RpFd+87t5/
9xi7b+zMq+9aXVi2x+e+8t3bH3976EdnLLpo+Z9fLd3p0KqlNzzwn97jDpj3tR/97l9dx0wpP/V7v/7HeyN2+8ziS255dN3AXT5d
fd5ND73cd8JBX/zGsj88V7zNPnPOuOq3T9Vt8cljvnz5bX97a8iuR55w4c9XrS3Z8ZDKb11//wu9ttt/7lk/XLmmy5Z7HXvKlSue
eHf4x4866eJfPvL6gJ2nH//tGx98qc/4T33h6z/+/bPdt9579uk/+M0/Pxj1ic9+6bJbH3tz8OQjai/42cP/3XyHgxec85P7nu+5
7X7HffWau58uSnwMtQwp5QiuDOmfFeGUYb2/HAGUIZPXiHwuQyteKvOyDK3/i5FfZdjoP5x5UoZNff+Q62Voo7dROVuGtn03mXtl
aJc31TlUhvbMFrlQhg6IWFldho5Lmh1bhuWTZwyO8n+vDeT/TMvV4cE8y541nTU+kS1l6ORhmk4vQ3aMVnVeGbJq0K4TypCNY5cd
WYYsHsLtkDJk/0h2+5YhZwb026kMuTav0dZlyNHpnTYrQ27Pcm16GfJism8TypBPc54bU4Y8nPptVRlybV7j0MFProzyf+80+f/Y
pAsAtHW58n7BwAbKEMq6iZbKENjykQ+VIcxVNE1lCHoxUX0Zgl5MVF+GoBcT1Zch9VlhJSIA0FEGH3Xve1H+3ywl/0f6JP17/f3/
PfX/f7j/f2Da87vNqjqhck559eKJs+ZXJg7Gr7owdvN2vmZASUG0pqNnyj16NH2H0eFeLRwuLCmIRoR6t3C4yC8TAABAFnvu3YIz
o/yfyPqJ8Kf/X/+//n/9//r/9f/r/9f/r/9f/7/+f/3/+v/1/+v/z90ypH6xNa/ec0OU//tuIP+3x4PS/6//X/+//n/9//r/9f/r
/9f/r/9f/7/+f/3/+v/1/3dMGXqtOuOpKP/3S8n/1v/n7/r/Putf/9/X+n8AAID8U3T9+XtH+T+R7nsnHeuXcf7vJf+3Tf5P/x10
q1lYXl0TS75Hooe/dy6PGJQ0e7oVpXxrBQ3f9YR59Y/dLyoAAMAmuvzd2CtR/k/EzsR1AFPX/wNkIPBO8e6Bd4qPD7xTfHrgneIn
Bd4pfmXgneIrA+8UfyHwTvGSwDvFdw116/NEGQLfAf6MnGpa2fmgdw6M8n/pBvJ/O5Qr8E7xhwLvFF8XeKf4iMA7xacE3ik+L/BO
8aWBd4ovD7xT/PHAO8ULA+8UHxt4p/i0wDvFawLvFL801K3PE2UIfAf4Z7JitOqIN9Yui/J//zT5/+ripvzfieUKfKf4SYHvFD8z
8J3ilwS+U/w1ge8Uf1/I205EZQh524moDJm+VFp5BABkZN2OJ+wW5f8BKfk/Upr0b/3/2df/X7hnwZirw+j/b/g6JWnPHDBpScPh
0hYOn1JSEA1l9W/h8KleBQAAgBBMvnF0lyj/D2wM5036Z5z/e7dX/i9Nf25swcLaZgG6lwEDAwYGDAAAAFpW/ML7D0b5f1Ai4CYd
G5hx/t+sNfl/QAvnzl8Uq57bLBknwl6pIQNDBrk9ZFDSbDVNUcoTvKCqev7c+ZXlFWWzqyprY5W1Nb28NAEAAG1s7YJnu0b5f3Bj
GG4yOOP836c1+X9YC+fGKmL1kXBCRXltrDo57CZaEiYZODBwYOBgQwMHJQWT0tyhsa9nYXWspv68svmVZTWV5Qtr5lXVlpVXzimb
VV1eOXve+LL4r2HZcdVVC8oWlM+vNBIBAAD5YvfBK2qi/D8kfjs55Q/NOP/3bcP8HyuvrlicnFkT+W6UgQMDBwYOcmfgoKRgVJpP
2Kfp59Jwh1mx46qqY/Wfq/5nVL6g/n9UV1XVGnUAAIC298qFxy+P8v/QxujTJPP5/77m/8V4MT4/Y7wXSQAAyBO3LVs1J8r/wxpD
cIP36+rqCpPOK252ZcAoOUxYtNNQ9QMAAIBcsPrIBXdG+X94/Hb/pPxflHRer2b5v2GycMKc2KJmPQIGCQAAACArnbNs7qIo/4+I
3x4Q/1gf/+seS7oYYNHoPT+/5Io7/v7OsI/NPPE7v/jLa/0nHbbw3J/+8cXNtj9w/tnX3vNMt62mzjrt+3c++f7I3Y8++dJf/fWN
QR85vOb8m//0Sr+J0yq+ed29/+4xdt/YmVfftbqwbI/PfeW7tz/+9tCPzlh00fI/v1q606FVS2944D+9xx0w72s/+t2/uo6ZUn7q
9379j/dG7PaZxZfc8ui6gbt8uvq8mx56ue+Eg774jWV/eK54m33mnHHVb5+q2+KTx3z58tv+9taQXY884cKfr1pbsuMhld+6/v4X
em23/9yzfrhyTZct9zr2lCtXPPHu8I8fddLFv3zk9QE7Tz/+2zc++FKf8Z/6wtd//Ptnu2+99+zTf/Cbf34w6hOf/dJltz725uDJ
R9Re8LOH/7v5DgcvOOcn9z3fc9v9jvvqNXc/XZT4GGoZUsoRXBnSPyvCKcN6fzkCKEMmrxH5XIZWvFTmZRla/xcjv8qw0X8486QM
m/r+IdfL0EZvo3K2DG37bjL3ytAub6pzqAztmS1yoQwdELGyugwdlzTbtwxNX6zhq9319JlLovw/cgP5f8OPqvUPKh+fNZ01PpEt
ZejkYZpOL0N2jFZ1XhmyatCuE8qQjWOXHVmGLB7C7ZAyZP9IdvuWIWcG9NupDLk2r9HWZcjR6Z02K0Nuz3JtehnyYrJvE8qQT3Oe
G1OGPJz6bVUZcm1e49yLrrsqyv+jUvJ/xPX/Clz/L/uv/zci5R4p1/8b2cJh1/9z/T8AAAjLm9f2Wxnl/y1S8n+m/f/JO3zp/wcA
AIDsNPGZs9+O8n9Z/PbA+MfU9f/tsIwh8JXiDwW+Unxd4CvFR2T7Uqcp0/c6eOr+E/aacsiR+0zYZb8DprRxGQJfKT4v8JXiSwNf
Kb488JXijwe+Urww8JXiYwNfKT4t8JXiNYGvFL80b6+VlmEZ8v2ScRsqQ1Zc16DL0lvOivL/6JT8H7H+v8D6f+v/mx3e6PX/ZS0c
tv4fAADoIK+vWrU4yv9bpuT/TNf/j05OhNb/AwAAQFaavfqOa6L8PyZ+e1DSsdyf/x9n/t/8fwuHc2b+f1yah9H40BpG4hpn/8eX
VVRVzo1Vl9XOK6+s/0+sLLFAwLoAAAAI3tDJe4yM8v9WKfk/0/n/McmJ0Pw/AAAAZKVjil+eEuX/reO3k+f8k5P7+uf/+wU5/z8k
/Yx+fHCkqrJicfJjSsyE97ds4P/3sWwgzGUD6X9ejT/w6NemrKqyrGmI0UIDAABoIyvGrTk9yv/bpOT/TOf/t06Odub/AQAAICsd
dfOKl6L8PzZ+e0j8Y+r+f+2xB1Ke7OPXbHeFcLczbCjDTYHv6vho4Ls6vhf4ro7hbmfYUIYDAt/VsSrwXR0vCnxXx9sD39VxdeC7
OvYIfFfHiYHv6nh44Ls6nhz4ro65sJ1h8vfWdeDgt6P8v22a/H9s8cbn/w2dek/guz++mBW7P3ZeGTp5mKbTy5Ado1WdV4asGrTr
hDJk49hlR5Yhi4dwO6QMqc8KMxEAQEd5a+rDM6P8v11K/o/k/vX/S13/P/8b+fuk3COlkX9sC4fjjfzbtnC4rRv5S1s4vOFG/tI0
D6PxoSX69Btb+V3nHwAAaMGUw8Y9GeX/xNXChuZV/u8r/8v/uZ7/+64v/0cJXfYHAAAyMePQGZOj/L99YzhvkvvX/2/f/D8ofaKP
glOLV//vY9DAoEGeDxqUNLsMaItX+DfAAAAAHWzqzOfejfL/+Pjt4UnHMp//b1X+F+PFeDG+HWK81A0AAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABCe
/wENiY0CAAAQAA==
"""
let fixtureSha = "915b9ff98ee0e32fcdb269f149942d63f1920768ed7ad99df7f993b6a7647a9f"

let seed : byte[] =
    use packed = new MemoryStream(Convert.FromBase64String fixture)
    use gzip = new GZipStream(packed, CompressionMode.Decompress)
    use raw = new MemoryStream()
    gzip.CopyTo raw
    raw.ToArray()

// ---- Helpers ----

let ok what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: unexpected %A" what e

let expect what want (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Err e when e = want -> ()
    | VfsScope.Err e -> failwithf "%s: expected %A, got %A" what want e
    | VfsScope.Ok _ -> failwithf "%s: expected %A, got success" what want

let must what (result: Result<'a, BlockTree.ErrorCode>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: raw tree: %A" what e

let same what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    same (what + " length") expected.Length actual.Length
    if not (expected.AsSpan().SequenceEqual(ReadOnlySpan<byte> actual)) then
        let i = Seq.find (fun i -> expected.[i] <> actual.[i]) (seq { 0 .. expected.Length - 1 })
        failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]

let ascii (s: string) = Encoding.ASCII.GetBytes s
let at (path: string) = path.Split '/'
let gib n = int64 n <<< 30
/// Never zero, so stale data cannot pass for a hole.
let pattern seed n = Array.init n (fun i -> byte (1 + (i * 31 + i / 256 * 7 + seed) % 255))
let overlay offset (patch: byte[]) (data: byte[]) =
    Array.concat [ Array.take offset data; patch; Array.skip (offset + patch.Length) data ]

// ---- Expected contents, declared by path ----

/// A file is its size plus the segments that are not holes.
type Entry =
    | Folder
    | Content of size: int64 * segments: (int64 * byte[]) list
type Tree = Map<string, Entry>

let whole (data: byte[]) = Content(int64 data.Length, [ 0L, data ])
let text (s: string) = whole (ascii s)

let tailAt = gib 5 + 123L
let tail = pattern 5 9000
let sparse tail = Content(tailAt + 9000L, [ 0L, ascii "sparse-head"; tailAt, tail ])
/// The first patch crosses the ends of both a 4056-byte extent and a page.
let boundary = pattern 1 10000 |> overlay 4040 (pattern 77 100)

let sentinel = "diverge.txt"
let common : Tree =
    Map [ "data", Folder
          "docs", Folder
          "docs/nested", Folder
          "docs/nested/deep", Folder
          "docs/nested/deep/note.txt", text "deeply nested note\n"
          "docs/readme.txt", text "legacy readme\n"
          "empty.bin", whole [||] ]
let extend (entries: (string * Entry) list) : Tree =
    entries |> List.fold (fun tree (path, entry) -> Map.add path entry tree) common
let doomed = "deleted-later.txt", text "present in snapshot and branch, deleted from main\n"

let mainTree =
    extend [ "data/boundary.bin", whole (overlay 8100 (pattern 201 60) boundary)
             "data/sparse.bin", sparse tail
             sentinel, text "main contents\n"
             "docs/main-only.txt", text "only on main\n" ]
let snapTree =
    extend [ "data/boundary.bin", whole boundary
             "data/sparse.bin", sparse tail
             doomed
             sentinel, text "original contents\n" ]
let branchTree =
    extend [ "data/boundary.bin", whole (overlay 4050 (pattern 101 40) boundary)
             "data/sparse.bin", sparse (overlay 4000 (ascii "BRANCH-ABOVE-4GIB") tail)
             doomed
             sentinel, text "branch contents, longer than the original\n"
             "docs/branch-only.txt", text "only on branch-dev\n" ]

/// "main" is the primary filesystem; the others are named roots.
let main, snap, branch = "main", "snap-v1", "branch-dev"
/// Whether each root is writable, and its contents.
let legacy : Map<string, bool * Tree> =
    Map [ main, (true, mainTree); snap, (false, snapTree); branch, (true, branchTree) ]
/// Paths each legacy root must not resolve. The first predates every root.
let absent =
    [ main, [ "deleted-early.txt"; "deleted-later.txt"; "docs/branch-only.txt" ]
      snap, [ "deleted-early.txt"; "docs/main-only.txt"; "docs/branch-only.txt" ]
      branch, [ "deleted-early.txt"; "docs/main-only.txt" ] ]

// ---- Verification ----

let mount (disk: Disk) = CowFs.openVolume disk.Device |> ok "mount"
let view primary name =
    if name = main then primary else CowFs.openRoot primary (ascii name) |> ok ("open " + name)

/// The part of a file in [offset, offset + count), holes as zeros.
let slice (segments: (int64 * byte[]) list) (offset: int64) count =
    let want = Array.zeroCreate<byte> count
    for start, data in segments do
        let lo = max offset start
        let hi = min (offset + int64 count) (start + int64 data.Length)
        if lo < hi then Array.blit data (int (lo - start)) want (int (lo - offset)) (int (hi - lo))
    want

/// Head and hole, holes at each power of two up to 4 GiB, then from the hole
/// before the tail to past the end of the file.
let windows =
    [ 0L, 12288
      gib 1 - 4096L, 8192
      gib 2 - 4096L, 8192
      gib 4 - 8192L, 16384
      gib 5 - 4096L, 4096 + 123 + 9000 + 100 ]

let checkFile what volume path size segments =
    let read offset count = CowFs.readRange volume path offset count |> ok what
    if size <= 65536L then
        sameBytes what (slice segments 0L (int size)) (CowFs.readFile volume path |> ok what)
    else
        // Never read a huge sparse file whole.
        for offset, count in windows do
            let present = int (min (int64 count) (size - offset))
            sameBytes (sprintf "%s at %d" what offset) (slice segments offset present) (read offset count)
    sameBytes (what + " at EOF") [||] (read size 10)

let rec listing volume (path: string[]) : (string * VfsScope.EntryKind * int64) list =
    CowFs.list volume path |> ok "list" |> Array.toList
    |> List.collect (fun (e: VfsScope.DirEntry) ->
        let child = Array.append path [| e.Name |]
        let name = String.concat "/" child
        let stat : VfsScope.Stat = CowFs.stat volume child |> ok "stat"
        same (name + " stat") (e.Kind, e.Size) (stat.Kind, stat.Size)
        (name, e.Kind, e.Size) :: (if e.Kind = VfsScope.Dir then listing volume child else []))

let checkTree label volume (tree: Tree) =
    let entries =
        Map.toList tree
        |> List.map (fun (path, entry) ->
            match entry with
            | Folder -> path, VfsScope.Dir, 0L
            | Content(size, _) -> path, VfsScope.File, size)
    same (label + " listing") entries (List.sort (listing volume [||]))
    for KeyValue(path, entry) in tree do
        match entry with
        | Folder -> ()
        | Content(size, segments) -> checkFile (label + ":" + path) volume (at path) size segments

let beginRoot db name =
    (if name = main then BlockTree.beginRead db else BlockTree.beginReadRoot db (ascii name)) |> must name

/// The stored superblock record of each root, read beneath CowFs.
let supers (disk: Disk) (names: string list) : Map<string, byte[] option> =
    let db = BlockTree.openVolume disk.Device |> must "open"
    names
    |> List.map (fun name ->
        let tx = beginRoot db name
        let raw = BlockTree.get tx [| 0uy |] |> must name
        BlockTree.finish tx
        name, raw)
    |> Map.ofList

let isV1 (raw: byte[] option) =
    match raw with
    | Some b -> b.Length >= 8 && Array.take 8 b = [| 67uy; 111uy; 119uy; 70uy; 115uy; 0uy; 0uy; 1uy |]
    | None -> false

let names (roots: Map<string, bool * Tree>) = roots |> Map.toList |> List.map fst
let legacySupers =
    use disk = new Disk(seed, false)
    supers disk (names legacy)

/// Check every root. `edits` holds the new sentinel of each root written since
/// version 1: exactly those are upgraded, and nothing else in them changed.
let verify (disk: Disk) (roots: Map<string, bool * Tree>) (edits: Map<string, byte[]>) =
    let stored = supers disk (names roots)
    let primary = mount disk
    let named = [ for KeyValue(name, (writable, _)) in roots do if name <> main then yield name, writable ]
    same "named roots" named
        (CowFs.listRoots primary |> ok "roots" |> Array.toList
         |> List.map (fun (name, writable) -> Encoding.ASCII.GetString name, writable) |> List.sort)
    for KeyValue(name, (_, tree)) in roots do
        let volume = view primary name
        match Map.tryFind name edits with
        | Some data ->
            checkTree name volume (Map.add sentinel (whole data) tree)
            same (name + " still has a version 1 signature") false (isV1 stored.[name])
        | None ->
            checkTree name volume tree
            same (name + " superblock record") legacySupers.[name] stored.[name]
    for name, paths in absent do
        for path in paths do
            expect (name + ":" + path) VfsScope.NotFound (CowFs.stat (view primary name) (at path))
            expect (name + ":" + path) VfsScope.NotFound (CowFs.readFile (view primary name) (at path))
    CowFs.close primary

// ---- Tests ----

/// Several extents, so that a partly applied write cannot look complete.
let mainEdit, branchEdit, copyEdit = pattern 33 9000, pattern 44 9500, pattern 55 8500

let denyAll label volume =
    let denied what result = expect (label + " " + what) VfsScope.Denied result
    denied "replace contents" (CowFs.writeFile volume (at sentinel) mainEdit)
    denied "create" (CowFs.writeFile volume (at "new.txt") mainEdit)
    denied "write range" (CowFs.writeRange volume (at "data/sparse.bin") (gib 4) [| 1uy |])
    denied "truncate" (CowFs.truncate volume (at "data/boundary.bin") 1L)
    denied "mkdir" (CowFs.mkdir volume (at "new"))
    denied "unlink" (CowFs.unlink volume (at "empty.bin"))
    denied "rename" (CowFs.rename volume (at "empty.bin") (at "moved.bin"))
    denied "replace" (CowFs.replace volume (at "empty.bin") (at sentinel))

let fixtureIsFrozen () =
    same "size" (1 <<< 20) seed.Length
    same "SHA-256" fixtureSha (Convert.ToHexString(SHA256.HashData seed).ToLowerInvariant())
    for KeyValue(name, raw) in legacySupers do same (name + " is version 1") true (isV1 raw)

let sealedMedia () =
    use disk = new Disk(seed, false)
    verify disk legacy Map.empty
    let primary = mount disk
    for name in names legacy do
        let volume = view primary name
        denyAll name volume
        expect (name + " snapshot") VfsScope.Denied (CowFs.snapshot volume (ascii "new"))
        expect (name + " clone") VfsScope.Denied (CowFs.clone volume (ascii "new"))
    expect "drop" VfsScope.Denied (CowFs.dropRoot primary (ascii branch))
    CowFs.close primary
    verify disk legacy Map.empty
    // Count omits requests which the device refused; Invalid has those.
    same "writes and flushes" (0, 0) (disk.Count, disk.Invalid)
    sameBytes "sealed image" seed (disk.Image())

let readsDoNotUpgrade () =
    use disk = new Disk(seed, true)
    verify disk legacy Map.empty
    let primary = mount disk
    denyAll snap (view primary snap)
    CowFs.close primary
    same "writes" 0 disk.Writes
    sameBytes "image after reads" seed (disk.Image())

/// Edit main of a private fixture copy beneath CowFs. The commit writes valid
/// page checksums, so only CowFs can object to the resulting image.
let forge (edit: BlockTree.Transaction -> unit) =
    use disk = new Disk(seed, true)
    let tx = BlockTree.openVolume disk.Device |> must "open" |> BlockTree.beginWrite |> must "begin"
    edit tx
    BlockTree.commit tx |> must "commit"
    disk.Image()

/// Every key and value of each legacy root. Opening audits the whole tree.
let records image =
    use disk = new Disk(image, false)
    let db = BlockTree.openVolume disk.Device |> must "open"
    [ for name in names legacy do
        let tx = beginRoot db name
        let found = ResizeArray<byte[] * byte[]>()
        BlockTree.scan tx [| 0uy |] None (fun key value -> found.Add(key, value); true) |> must "scan"
        BlockTree.finish tx
        yield name, List.ofSeq found ]

let unknownVersion () =
    let version = Array.append (Array.take 7 legacySupers.[main].Value) [| 255uy |]
    let unknown = Array.append version (Array.skip 8 legacySupers.[main].Value)
    let image = forge (fun tx -> BlockTree.put tx [| 0uy |] unknown |> must "put")
    use disk = new Disk(image, true)
    same "stored record" (Some unknown) (supers disk [ main ]).[main]
    expect "open" VfsScope.BackendError (CowFs.openVolume disk.Device)
    same "writes" (0, 0) (disk.Writes, disk.Invalid)
    sameBytes "refused image" image (disk.Image())

/// Version 1 has no hard links, so two entries may never share an inode.
let duplicateInode () =
    let key name = Array.append [| 1uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 1uy |] (ascii name)
    let image =
        forge (fun tx ->
            same "link name" None (BlockTree.get tx (key "empty-link.bin") |> must "get link")
            let entry = BlockTree.get tx (key "empty.bin") |> must "get entry"
            BlockTree.put tx (key "empty-link.bin") entry.Value |> must "put")
    let before = records image
    use disk = new Disk(image, true)
    match CowFs.openVolume disk.Device with
    | VfsScope.Err e -> same "open" VfsScope.BackendError e
    | VfsScope.Ok volume ->
        expect "first write" VfsScope.BackendError (CowFs.writeFile volume (at sentinel) mainEdit)
        CowFs.close volume
    same "invalid requests" 0 disk.Invalid
    // Writes to unreferenced pages are harmless; publishing a root is not.
    let after = disk.Image()
    sameBytes "superblock pages" (Array.take 8192 image) (Array.take 8192 after)
    same "records" before (records after)

let firstWrite name data () =
    let prepare disk =
        let volume = view (mount disk) name
        fun () ->
            match CowFs.writeFile volume (at sentinel) data with
            | VfsScope.Ok () -> true
            | VfsScope.Err _ -> false
    let check succeeded disk =
        let applied =
            let primary = mount disk
            let found = CowFs.readFile (view primary name) (at sentinel) |> ok "read sentinel"
            CowFs.close primary
            found = data
        // Otherwise verify insists on the complete old state.
        verify disk legacy (if succeeded || applied then Map [ name, data ] else Map.empty)
    sweep (name + " first write") seed prepare check

let independentUpgrades () =
    /// Apply one edit on a fresh mount, verify after a reopen, return the image.
    let step image roots edits (edit: CowFs.Volume -> unit) =
        use disk = new Disk(image, true)
        let primary = mount disk
        edit primary
        CowFs.close primary
        let image = disk.Image()
        use reopened = new Disk(image, true)
        verify reopened roots (Map edits)
        image
    let put volume data = CowFs.writeFile volume (at sentinel) data |> ok "write sentinel"

    let image = step seed legacy [ main, mainEdit ] (fun primary -> put primary mainEdit)
    let image = step image legacy [ main, mainEdit; branch, branchEdit ] (fun primary -> put (view primary branch) branchEdit)
    let copy = "snap-copy"
    step image (Map.add copy (true, snapTree) legacy) [ main, mainEdit; branch, branchEdit; copy, copyEdit ] (fun primary ->
        let source = view primary snap
        denyAll "snapshot after upgrades" source
        let volume = CowFs.clone source (ascii copy) |> ok "clone snapshot"
        checkTree "unwritten clone" volume snapTree
        put volume copyEdit)
    |> ignore

for name, test in
    [ "frozen fixture", fixtureIsFrozen
      "sealed media", sealedMedia
      "reads do not upgrade", readsDoNotUpgrade
      "unknown version", unknownVersion
      "duplicate inode", duplicateInode
      "main first write", firstWrite main mainEdit
      "branch first write", firstWrite branch branchEdit
      "independent upgrades", independentUpgrades ] do
    test ()
    printfn "ok %s" name
printfn "CowFs version 1 recovery: PASS"

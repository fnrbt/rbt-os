#load "../../lib/storage/VfsScope.fs"
#load "../../lib/storage/VfsMount.fs"
open System
open System.Collections.Generic
open VfsScope

// Sparse durable store: multi-GiB offsets cost nothing, and whole-file calls
// are counted so that range operations can be shown not to use them.
type SparseFile() =
    member val Size = 0L with get, set
    member val Data = Dictionary<int64, byte>() with get

type Disk() =
    let files = Dictionary<string, SparseFile>()
    let dirs = HashSet<string>([ "" ])
    let key (segs: string[]) = String.Join("/", segs)
    let parentOf (k: string) =
        let i = k.LastIndexOf('/')
        if i < 0 then "" else k.Substring(0, i)
    let nameOf (k: string) = k.Substring(k.LastIndexOf('/') + 1)
    let childrenOf k (all: seq<string>) =
        all |> Seq.filter (fun c -> c <> "" && parentOf c = k) |> Seq.sort |> Seq.toArray

    member val WholeCalls = 0 with get, set
    /// Mutation hooks entered, whether or not they succeed.
    member val Mutations = 0 with get, set
    /// Stats of paths that do not exist.
    member val Misses = 0 with get, set
    member val Flushes = 0 with get, set
    member val FlushOk = true with get, set
    /// Extra raw names reported in the store root.
    member val RawNames : string list = [] with get, set
    /// Stat errors to inject, by path.
    member val StatErrors = Dictionary<string, ScopeError>() with get

    member disk.Provider : Provider =
        let withFile segs (f: SparseFile -> ScopeResult<_>) =
            let k = key segs
            if dirs.Contains k then Err IsDirectory
            elif files.ContainsKey k then f files.[k]
            else Err NotFound
        let readAt segs offset len =
            withFile segs (fun f ->
                let n = int (max 0L (min (int64 len) (f.Size - offset)))
                Ok (Array.init n (fun i ->
                    match f.Data.TryGetValue(offset + int64 i) with
                    | true, b -> b
                    | _ -> 0uy)))
        let put (f: SparseFile) offset (data: byte[]) =
            data |> Array.iteri (fun i b -> f.Data.[offset + int64 i] <- b)
            f.Size <- max f.Size (offset + int64 data.Length)
        let store : BackingStore =
            { Stat = fun segs ->
                let k = key segs
                if disk.StatErrors.ContainsKey k then Err disk.StatErrors.[k]
                elif dirs.Contains k then Ok { Kind = Dir; Size = 0L }
                elif files.ContainsKey k then Ok { Kind = File; Size = files.[k].Size }
                else
                    disk.Misses <- disk.Misses + 1
                    Err NotFound
              List = fun segs ->
                let k = key segs
                if files.ContainsKey k then Err NotDirectory
                elif not (dirs.Contains k) then Err NotFound
                else
                    let ds = childrenOf k dirs |> Array.map (fun c -> { Name = nameOf c; Kind = Dir; Size = 0L })
                    let fs = childrenOf k files.Keys |> Array.map (fun c -> { Name = nameOf c; Kind = File; Size = files.[c].Size })
                    let raw =
                        if k = "" then disk.RawNames |> List.map (fun n -> { Name = n; Kind = Dir; Size = 0L }) |> Array.ofList
                        else [||]
                    Ok (Array.concat [ ds; fs; raw ])
              ReadFile = fun segs ->
                disk.WholeCalls <- disk.WholeCalls + 1
                withFile segs (fun f -> readAt segs 0L (int f.Size))
              WriteFile = fun segs data ->
                disk.Mutations <- disk.Mutations + 1
                disk.WholeCalls <- disk.WholeCalls + 1
                let k = key segs
                if dirs.Contains k then Err IsDirectory
                elif not (dirs.Contains(parentOf k)) then Err NotFound
                else
                    let f = SparseFile()
                    put f 0L data
                    files.[k] <- f
                    Ok ()
              Delete = fun segs ->
                disk.Mutations <- disk.Mutations + 1
                let k = key segs
                if files.Remove k then Ok ()
                elif not (dirs.Contains k) then Err NotFound
                elif (childrenOf k dirs).Length + (childrenOf k files.Keys).Length > 0 then Err NotEmpty
                else
                    dirs.Remove k |> ignore
                    Ok ()
              Mkdir = fun segs ->
                disk.Mutations <- disk.Mutations + 1
                let k = key segs
                if dirs.Contains k || files.ContainsKey k then Err AlreadyExists
                elif not (dirs.Contains(parentOf k)) then Err NotFound
                else
                    dirs.Add k |> ignore
                    Ok () }
        let move replace src dst =
            disk.Mutations <- disk.Mutations + 1
            withFile src (fun f ->
                let d = key dst
                if dirs.Contains d then Err IsDirectory
                elif not (dirs.Contains(parentOf d)) then Err NotFound
                elif files.ContainsKey d && not replace then Err AlreadyExists
                else
                    files.Remove(key src) |> ignore
                    files.[d] <- f
                    Ok ())
        let truncate segs size =
            disk.Mutations <- disk.Mutations + 1
            withFile segs (fun f ->
                for at in f.Data.Keys |> Seq.filter (fun at -> at >= size) |> Seq.toArray do
                    f.Data.Remove at |> ignore
                f.Size <- size
                Ok ())
        let writeAt segs offset (data: byte[]) =
            disk.Mutations <- disk.Mutations + 1
            withFile segs (fun f ->
                put f offset data
                Ok data.Length)
        let flush () =
            disk.Flushes <- disk.Flushes + 1
            disk.FlushOk
        createDurableProvider store (move false) truncate readAt writeAt (move true) flush

let mutable passed = 0
let equal label expected actual =
    if expected <> actual then failwithf "FAIL [%s]: expected %A, got %A" label expected actual
    passed <- passed + 1
let ok label result =
    match result with
    | Ok v ->
        passed <- passed + 1
        v
    | Err e -> failwithf "FAIL [%s]: expected Ok, got Err %A" label e
let err label expected result =
    match result with
    | Ok _ -> failwithf "FAIL [%s]: expected Err %A, got Ok" label expected
    | Err e -> equal label expected e

let bytes (s: string) = Text.Encoding.ASCII.GetBytes s
let text (b: byte[]) = Text.Encoding.ASCII.GetString b
let quota = Int64.MaxValue
let full provider = ok "full grant" (issueRootGrant provider 1L "" ReadWrite quota 1000)
let mount label root path subtree = ok label (VfsMount.mount root path subtree)
let names label grant path = ok label (list grant path) |> Array.map (fun e -> e.Name) |> Array.sort
let readText label grant path = text (ok label (read grant path))

/// Fresh disk with the given directories and files, plus a full grant on it.
let disk dirs files =
    let d = Disk()
    let g = full d.Provider
    for p in dirs do ok ("seed " + p) (mkdir g p)
    for p, s in files do ok ("seed " + p) (write g p (bytes s))
    d, g

// Mount path validation.
do
    let _, root = disk [ "home"; "home/me" ] [ "file", "x" ]
    let _, sub = disk [] []
    for p in [ ""; "."; "/"; "/home"; "home/"; "home//me"; "home/./me"; "./home"; ".."; "home/../home"; "home\\me" ] do
        err (sprintf "mount path %A" p) InvalidPath (VfsMount.mount root p sub)
    err "missing mount point" NotFound (VfsMount.mount root "none" sub)
    err "file mount point" NotDirectory (VfsMount.mount root "file" sub)
    revoke sub
    err "revoked subtree" Revoked (VfsMount.mount root "home" sub)

// Shadowing, listing, component-exact prefixes, traversal, protected paths.
do
    let _, root =
        disk [ "a"; "a/b"; "a/bc"; "ab" ]
             [ "a/b/hidden", "old"; "a/bc/near", "near"; "ab/far", "far"; "top", "top" ]
    let _, sub = disk [ "dir" ] [ "inner", "new"; "dir/deep", "deep" ]
    let g = full (mount "graft" root "a/b" sub)
    equal "root list" [| "a"; "ab"; "top" |] (names "list" g "")
    equal "ancestor list" [| "b"; "bc" |] (names "list" g "a")
    equal "mount list" [| "dir"; "inner" |] (names "list" g "a/b")
    equal "mount stat" Dir (ok "stat" (stat g "a/b")).Kind
    equal "ancestor stat" Dir (ok "stat" (stat g "a")).Kind
    err "shadowed file" NotFound (read g "a/b/hidden")
    equal "grafted file" "new" (readText "read" g "a/b/inner")
    equal "nested file" "deep" (readText "read" g "a/b/dir/deep")
    equal "similar sibling" "near" (readText "read" g "a/bc/near")
    equal "similar parent" "far" (readText "read" g "ab/far")

    ok "write inside" (write g "a/b/made" (bytes "m"))
    equal "lands in subtree" "m" (readText "read" sub "made")
    err "not in root" NotFound (stat root "a/b/made")
    ok "write outside" (write g "a/bc/made" (bytes "r"))
    equal "lands in root" "r" (readText "read" root "a/bc/made")

    for p in [ "../x"; "a/b/../bc/near"; "a/b/../../top"; "/a/b/inner"; "a//b"; "a\\b" ] do
        err ("traversal read " + p) InvalidPath (read g p)
        err ("traversal write " + p) InvalidPath (write g p [||])

    for p in [ "a"; "a/b" ] do
        err ("delete " + p) Denied (delete g p)
        err ("mkdir " + p) AlreadyExists (mkdir g p)
        err ("write " + p) IsDirectory (write g p [||])
        err ("truncate " + p) IsDirectory (truncate g p 0L)
        err ("move " + p) IsDirectory (rename g p "moved")
        err ("replace " + p) IsDirectory (renameReplace g "top" p)

    // Moves stay on one side of the boundary.
    for move in [ rename; renameReplace ] do
        err "move in" Denied (move g "top" "a/b/top")
        err "move out" Denied (move g "a/b/inner" "inner")
    err "replace across" Denied (renameReplace g "top" "a/b/inner")
    equal "source kept" "top" (readText "read" g "top")
    equal "target kept" "new" (readText "read" g "a/b/inner")
    ok "move in subtree" (rename g "a/b/inner" "a/b/dir/inner")
    err "no clobber" AlreadyExists (rename g "a/b/dir/inner" "a/b/dir/deep")
    ok "replace in subtree" (renameReplace g "a/b/dir/inner" "a/b/dir/deep")
    equal "replaced" "new" (readText "read" sub "dir/deep")
    ok "move in root" (rename g "top" "ab/top")
    equal "moved in root" "top" (readText "read" root "ab/top")

// The graft exists only while the root holds a directory at the mount point.
do
    // Everything at or below the graft fails, and nothing mutates either source.
    let unreachable (label: string) expected g (sub: Grant) =
        let e what = label + " " + what
        err (e "stat") expected (stat g "a/b")
        err (e "list") expected (list g "a/b")
        err (e "read point") expected (read g "a/b")
        err (e "stat below") expected (stat g "a/b/f")
        err (e "list below") expected (list g "a/b/d")
        err (e "read") expected (read g "a/b/f")
        err (e "read range") expected (readRange g "a/b/f" 0L 1)
        err (e "write") expected (write g "a/b/f" (bytes "x"))
        err (e "create") expected (write g "a/b/d/new" (bytes "x"))
        err (e "write range") expected (writeRange g "a/b/f" 0L [| 1uy |])
        err (e "truncate") expected (truncate g "a/b/f" 0L)
        err (e "mkdir") expected (mkdir g "a/b/new")
        err (e "delete") expected (delete g "a/b/f")
        err (e "rename") expected (rename g "a/b/f" "a/b/g")
        err (e "replace") expected (renameReplace g "a/b/f" "a/b/d/f")
        err (e "narrow") expected (narrow g 2L "a/b" ReadOnly quota 100)
        equal (e "subtree names") [| "d"; "f" |] (names "list" sub "")
        equal (e "subtree data") "sub" (readText "read" sub "f")
        equal (e "subtree dir") [||] (names "list" sub "d")
    let fresh () =
        let rootDisk, root = disk [ "a"; "a/b"; "a/c" ] [ "top", "top" ]
        let _, sub = disk [ "d" ] [ "f", "sub" ]
        let g = full (mount "anchored" root "a/b" sub)
        rootDisk, root, sub, g

    let _, root, sub, g = fresh ()
    let inner = ok "narrow" (narrow g 2L "a/b" ReadWrite quota 100)
    ok "delete anchor" (delete root "a/b")
    unreachable "deleted" NotFound g sub
    err "narrowed grant" NotFound (list inner "")
    equal "no phantom entry" [| "c" |] (names "list" g "a")
    equal "outside still works" "top" (readText "read" g "top")
    ok "write outside" (write g "a/c/new" (bytes "n"))
    err "mkdir cannot restore" Denied (mkdir g "a/b")
    err "file cannot replace" Denied (write g "a/b" (bytes "x"))
    err "anchor not recreated" NotFound (stat root "a/b")

    ok "file at anchor" (write root "a/b" (bytes "root file"))
    unreachable "replaced" NotDirectory g sub
    let listed = ok "list" (list g "a") |> Array.map (fun e -> e.Name, e.Kind) |> Array.sort
    equal "root's file listed as is" [| "b", File; "c", Dir |] listed
    err "file is protected" Denied (delete g "a/b")

    ok "remove file" (delete root "a/b")
    ok "restore anchor" (mkdir root "a/b")
    equal "graft returns" "sub" (readText "read" g "a/b/f")
    equal "listed again" [| "b"; "c" |] (names "list" g "a")

    let _, root, sub, g = fresh ()
    for p in [ "a/b"; "a/c"; "a" ] do ok ("delete " + p) (delete root p)
    unreachable "ancestor deleted" NotFound g sub
    err "ancestor stat" NotFound (stat g "a")
    err "ancestor list" NotFound (list g "a")
    err "ancestor mkdir" Denied (mkdir g "a")
    equal "no phantom ancestor" [| "top" |] (names "list" g "")
    ok "file at ancestor" (write root "a" (bytes "file"))
    unreachable "ancestor replaced" NotFound g sub
    equal "ancestor is a file" File (ok "stat" (stat g "a")).Kind
    err "ancestor file list" NotDirectory (list g "a")
    equal "ancestor file read" "file" (readText "read" g "a")

    // Errors reaching the anchor are reported, not treated as absence.
    let rootDisk, _, sub, g = fresh ()
    for e in [ BackendError; Denied; Revoked ] do
        rootDisk.StatErrors.["a/b"] <- e
        unreachable (sprintf "anchor %A" e) e g sub
    rootDisk.StatErrors.Clear()
    equal "anchor readable again" "sub" (readText "read" g "a/b/f")

// Range operations at large offsets never touch whole files.
do
    let rootDisk, root = disk [ "m" ] [ "f", "abcdef" ]
    let subDisk, sub = disk [] [ "f", "uvwxyz" ]
    let g = full (mount "ranges" root "m" sub)
    rootDisk.WholeCalls <- 0
    subDisk.WholeCalls <- 0
    let far = 5L * 1024L * 1024L * 1024L
    for p in [ "f"; "m/f" ] do
        equal "far write" 3 (ok "write" (writeRange g p far [| 1uy; 2uy; 3uy |]))
        equal "far size" (far + 3L) (ok "stat" (stat g p)).Size
        equal "far read" [| 2uy; 3uy |] (ok "read" (readRange g p (far + 1L) 100))
        equal "hole read" [| 0uy; 0uy |] (ok "read" (readRange g p (far - 2L) 2))
        equal "past end" [||] (ok "read" (readRange g p (far + 3L) 1))
        err "offset overflow" BackendError (writeRange g p Int64.MaxValue [| 1uy |])
        ok "truncate" (truncate g p 4L)
        equal "truncated" 4L (ok "stat" (stat g p)).Size
    equal "near read" "bcd" (text (ok "read" (readRange g "f" 1L 3)))
    equal "near graft read" "vwx" (text (ok "read" (readRange g "m/f" 1L 3)))
    equal "no whole-file calls" (0, 0) (rootDisk.WholeCalls, subDisk.WholeCalls)

    let plain = full (createProvider (memStore ()))
    ok "seed plain" (write plain "f" (bytes "abc"))
    let h = full (mount "no range hook" root "m" plain)
    err "no whole-file fallback" BackendError (writeRange h "m/f" 0L [| 1uy |])
    equal "plain unchanged" "abc" (readText "read" plain "f")

// Rights belong to each source; a grant on the composition narrows both.
do
    let rootDisk, root = disk [ "m"; "d" ] [ "f", "root" ]
    let subDisk, sub = disk [] [ "f", "sub" ]
    let readOnly (d: Disk) = ok "read-only" (issueRootGrant d.Provider 2L "" ReadOnly quota 1000)
    let denied (label: string) g (dir: string) =
        let p (name: string) = dir + name
        err (label + " write") Denied (write g (p "f") (bytes "x"))
        err (label + " create") Denied (write g (p "new") (bytes "x"))
        err (label + " range") Denied (writeRange g (p "f") 0L [| 1uy |])
        err (label + " truncate") Denied (truncate g (p "f") 0L)
        err (label + " mkdir") Denied (mkdir g (p "newdir"))
        err (label + " delete") Denied (delete g (p "f"))
        err (label + " rename") Denied (rename g (p "f") (p "g"))
        err (label + " replace") Denied (renameReplace g (p "f") (p "g"))

    let g = full (mount "read-only root" (readOnly rootDisk) "m" sub)
    denied "read-only root" g ""
    denied "read-only root dir" (ok "narrow" (narrow g 3L "" ReadWrite quota 1000)) ""
    denied "read-only root graft" g "m/"
    denied "read-only root graft grant" (ok "narrow" (narrow g 3L "m" ReadWrite quota 1000)) ""
    equal "graft still readable" "sub" (readText "read" g "m/f")

    // The ceiling survives a ReadWrite grant on the composition and more layers.
    let _, middle = disk [ "x" ] [ "f", "middle" ]
    let upperDisk, upper = disk [] [ "f", "upper" ]
    let l1 = full (mount "read-only base" (readOnly rootDisk) "m" middle)
    denied "layer over read-only root" (full (mount "layer" l1 "m/x" upper)) "m/x/"
    denied "layer beside read-only graft" (full (mount "layer" l1 "d" upper)) "d/"
    denied "overmount on read-only root" (full (mount "layer" l1 "m" upper)) "m/"
    let l2 = full (mount "writable base" root "m" middle)
    ok "layer over writable root" (write (full (mount "layer" l2 "m/x" upper)) "m/x/f" (bytes "upper"))
    let readOnlyMiddle = ok "read-only" (narrow middle 2L "" ReadOnly quota 1000)
    let l3 = full (mount "read-only middle" root "m" readOnlyMiddle)
    let l4 = full (mount "layer" l3 "m/x" upper)
    denied "layer over read-only graft" l4 "m/x/"
    ok "writable beside read-only graft" (write l4 "beside" (bytes "b"))
    denied "read-only layer" (full (mount "layer" l2 "m/x" (readOnly upperDisk))) "m/x/"
    equal "layers intact" [| "f" |] (names "list" upper "")
    equal "mounting leaves no trace" ([| "f"; "x" |], [||]) (names "list" middle "", names "list" middle "x")

    let h = full (mount "read-only subtree" root "m" (readOnly subDisk))
    denied "read-only subtree" h "m/"
    ok "writable root" (write h "new" (bytes "n"))

    let both = mount "writable sources" root "m" sub
    let ro = ok "composed read-only" (issueRootGrant both 4L "" ReadOnly quota 1000)
    denied "composed read-only" ro ""
    denied "composed read-only graft" ro "m/"
    equal "root intact" "root" (readText "read" root "f")
    equal "subtree intact" "sub" (readText "read" sub "f")

// Write authority is queried, never probed: mounting and re-layering attempt no
// mutation and look up no invented names, and refused mutations reach no store.
do
    let rootDisk, _ = disk [ "m"; "ro"; "ro/d" ] [ "f", "root"; "ro/f", "ro" ]
    let midDisk, mid = disk [ "x"; "x/y" ] [ "f", "mid"; "x/f", "midx" ]
    let topDisk, top = disk [ "d" ] [ "f", "top" ]
    let disks = [ rootDisk; midDisk; topDisk ]
    let quiet label action =
        for d in disks do
            d.Mutations <- 0
            d.Misses <- 0
        let result = action ()
        equal (label + " mutations") [ 0; 0; 0 ] (disks |> List.map (fun d -> d.Mutations))
        equal (label + " misses") [ 0; 0; 0 ] (disks |> List.map (fun d -> d.Misses))
        result
    let refused label g (dir: string) =
        quiet label (fun () ->
            equal (label + " query") false (canWriteAt g (dir + "f"))
            err (label + " write") Denied (write g (dir + "f") [||])
            err (label + " range") Denied (writeRange g (dir + "f") 0L [| 1uy |])
            err (label + " truncate") Denied (truncate g (dir + "f") 0L)
            err (label + " delete") Denied (delete g (dir + "f"))
            err (label + " mkdir") Denied (mkdir g (dir + "new"))
            err (label + " rename") Denied (rename g (dir + "f") (dir + "g"))
            err (label + " replace") Denied (renameReplace g (dir + "f") (dir + "g")))

    // Policies accumulate: a permissive one cannot lift an earlier restriction.
    let allowed = ref true
    let original = rootDisk.Provider
    let policed =
        original
        |> withWritePolicy (fun segs -> allowed.Value && (segs.Length = 0 || segs.[0] <> "ro"))
        |> withWritePolicy (fun _ -> true)
    let root = full policed
    refused "policy" root "ro/"
    refused "policy in narrowed grant" (ok "narrow" (narrow root 2L "ro" ReadWrite quota 1000)) ""
    quiet "policy moves" (fun () ->
        err "move into read-only" Denied (rename root "f" "ro/g")
        err "move out of read-only" Denied (rename root "ro/f" "g"))
    equal "query root and file" (true, true) (canWriteAt root "", canWriteAt root "f")
    equal "query normalizes" (true, false) (canWriteAt root "./m/.", canWriteAt root "./ro/./d")
    for p in [ "/f"; "../f"; "m//f"; "m/"; "m\\f" ] do
        equal ("query " + p) false (canWriteAt root p)
    let ro = ok "read-only" (narrow root 3L "" ReadOnly quota 1000)
    equal "query read-only lease" false (canWriteAt ro "f")

    // A read-only graft in a writable namespace, layered over in several places.
    let readOnlyMid = ok "read-only" (narrow mid 2L "" ReadOnly quota 1000)
    let layer label g path sub = quiet label (fun () -> full (mount label g path sub))
    let base1 = layer "read-only graft" root "m" readOnlyMid
    let inside = layer "inside read-only graft" base1 "m/x" top
    let deeper = layer "deeper in read-only graft" inside "m/x/d" mid
    let over = layer "over read-only graft" base1 "m" top
    let policy = layer "on read-only policy path" base1 "ro/d" top
    refused "read-only graft" base1 "m/"
    refused "inside" inside "m/x/"
    refused "deeper" deeper "m/x/d/"
    refused "over" over "m/"
    refused "policy path" policy "ro/d/"
    for g in [ base1; inside; deeper; over; policy ] do
        equal "namespace writable" true (canWriteAt g "f")
        ok "write beside" (write g "f" (bytes "root"))

    // The query follows policy changes and liveness, including through layers.
    let live = layer "writable graft" root "m" mid
    let upper = layer "writable layer" live "m/x" top
    equal "graft writable" true (canWriteAt upper "m/x/f")
    allowed.Value <- false
    refused "policy withdrawn" upper "m/x/"
    allowed.Value <- true
    ok "policy restored" (write upper "m/x/f" (bytes "top"))
    revoke mid
    equal "revoked source" (false, false) (canWriteAt upper "m/x/f", canWriteAt upper "f")
    equal "root outlives graft" true (canWriteAt root "f")
    retire original
    equal "original retired" (false, false) (isLive root, canWriteAt root "f")

// Source quotas and combined quotas are both enforced.
do
    let rootDisk, _ = disk [ "m" ] [ "f", "12345"; "m/hidden", "123" ]
    let subDisk, _ = disk [] [ "f", "12345" ]
    let root = ok "root quota" (issueRootGrant rootDisk.Provider 1L "" ReadWrite 10L 5)
    let sub = ok "subtree quota" (issueRootGrant subDisk.Provider 1L "" ReadWrite 8L 2)
    let provider = mount "quotas" root "m" sub
    let g = full provider
    err "subtree bytes" QuotaExceeded (write g "m/f" (Array.zeroCreate 9))
    err "subtree range" QuotaExceeded (writeRange g "m/f" 8L [| 1uy |])
    err "subtree truncate" QuotaExceeded (truncate g "m/f" 9L)
    err "root bytes include shadowed" QuotaExceeded (write g "f" (Array.zeroCreate 8))
    ok "second entry" (write g "m/two" [||])
    err "subtree entries" EntryLimitExceeded (write g "m/three" [||])
    err "subtree directories" EntryLimitExceeded (mkdir g "m/three")

    // Visible use is 10 bytes and 4 entries: f, m, m/f, m/two.
    let small = ok "combined" (issueRootGrant provider 5L "" ReadWrite 11L 4)
    err "combined graft bytes" QuotaExceeded (write small "m/f" (Array.zeroCreate 7))
    err "combined root bytes" QuotaExceeded (write small "f" (Array.zeroCreate 7))
    err "combined entries" EntryLimitExceeded (write small "new" [||])
    ok "exact combined limit" (write small "m/f" (Array.zeroCreate 6))

// Layered mounts, sibling isolation, and paths deeper than one path string.
do
    let _, root = disk [ "a"; "a/b"; "c" ] [ "r", "root" ]
    let _, one = disk [ "x" ] [ "one", "1"; "x/hidden", "h" ]
    let _, two = disk [] [ "two", "2" ]
    let _, three = disk [] [ "three", "3" ]
    let l1 = full (mount "layer 1" root "a/b" one)
    let l2 = full (mount "layer 2" l1 "a/b/x" two)
    let g = full (mount "layer 3" l2 "c" three)
    equal "layer 0" "root" (readText "read" g "r")
    equal "layer 1" "1" (readText "read" g "a/b/one")
    equal "layer 2" "2" (readText "read" g "a/b/x/two")
    equal "layer 3" "3" (readText "read" g "c/three")
    equal "layered list" [| "one"; "x" |] (names "list" g "a/b")
    err "layered shadow" NotFound (stat g "a/b/x/hidden")
    err "between grafts" Denied (rename g "c/three" "a/b/x/three")
    err "nested point" Denied (delete g "a/b/x")
    err "nested ancestor" Denied (delete g "a/b")

    let scoped = ok "scoped" (issueRootGrant (mount "again" l2 "c" three) 6L "c" ReadWrite quota 100)
    equal "scoped root" "3" (readText "read" scoped "three")
    err "scoped sibling" NotFound (stat scoped "a")
    err "scoped escape" InvalidPath (read scoped "../r")

    // Mount over a mount: the newest one wins.
    let over = full (mount "overmount" l1 "a/b" two)
    equal "overmounted" [| "two" |] (names "list" over "a/b")

    let mutable path = ""
    for _ in 1 .. maxPathDepth do
        path <- if path = "" then "d" else path + "/d"
        ok "deep mkdir" (mkdir one path)
    ok "quota walk crosses deep paths" (write g "c/new" (bytes "n"))
    let inner = ok "narrow" (narrow g 7L "a/b/d/d/d" ReadWrite quota 1000)
    let below = String.Join("/", Array.create (maxPathDepth - 4) "d")
    ok "deep write" (write inner (below + "/f") (bytes "deep"))
    ok "deep rename" (rename inner (below + "/f") (below + "/g"))
    equal "deep read" "deep" (readText "read" inner (below + "/g"))

// A layer needs its own anchor and every anchor beneath it.
do
    let _, root = disk [ "a"; "a/b"; "c" ] []
    let _, one = disk [ "x" ] [ "one", "1" ]
    let _, two = disk [] [ "two", "2" ]
    let _, three = disk [] [ "three", "3" ]
    let l1 = full (mount "layer 1" root "a/b" one)
    let l2 = full (mount "layer 2" l1 "a/b/x" two)
    let g = full (mount "layer 3" l2 "c" three)
    ok "delete inner anchor" (delete one "x")
    err "inner graft gone" NotFound (read g "a/b/x/two")
    err "inner graft write" NotFound (write g "a/b/x/two" (bytes "x"))
    equal "inner not listed" [| "one" |] (names "list" g "a/b")
    equal "outer graft kept" "1" (readText "read" g "a/b/one")
    ok "restore inner anchor" (mkdir one "x")
    equal "inner graft back" "2" (readText "read" g "a/b/x/two")
    ok "delete outer anchor" (delete root "a/b")
    err "outer graft gone" NotFound (read g "a/b/one")
    err "inner graft gone with outer" NotFound (read g "a/b/x/two")
    equal "neither listed" [||] (names "list" g "a")
    equal "sibling graft kept" "3" (readText "read" g "c/three")
    equal "upper source intact" "2" (readText "read" two "two")

    // Revoking a source stops the layers built on it, not those below.
    ok "restore outer anchor" (mkdir root "a/b")
    revoke two
    err "revoked layer" Revoked (read g "a/b/x/two")
    err "revoked layer list" Revoked (list g "a/b/x")
    err "revoked layer write" Revoked (write g "a/b/x/two" (bytes "x"))
    equal "layer below lives" "1" (readText "read" l1 "a/b/one")

// Revoking either source, or an ancestor of it, stops the whole composition.
do
    for revokeRoot in [ true; false ] do
        let _, root = disk [ "m" ] [ "f", "r"; "m/f", "shadowed" ]
        let _, parent = disk [ "s" ] [ "s/f", "s" ]
        let sub = ok "narrow" (narrow parent 8L "s" ReadWrite quota 100)
        let provider = mount "revocable" root "m" sub
        let g = full provider
        let child = ok "child" (narrow g 9L "m" ReadOnly quota 100)
        let layered = full (mount "upper" g "m" (full (createMemProvider ())))
        equal "live" "s" (readText "read" g "m/f")
        revoke (if revokeRoot then root else parent)
        for h in [ g; child; layered ] do
            equal "not live" false (isLive h)
            err "read revoked" Revoked (read h "f")
            err "list revoked" Revoked (list h "")
            err "flush revoked" Revoked (flush h)
        err "no fallthrough" Revoked (read g "m/f")
        err "no new grants" Revoked (issueRootGrant provider 1L "" ReadOnly 0L 0)
        let survivor, path = if revokeRoot then (parent, "s/f") else (root, "f")
        equal "other source unaffected" true (isLive survivor)
        ok "other source readable" (read survivor path) |> ignore

    let _, root = disk [ "m" ] []
    let _, sub = disk [] []
    let provider = mount "retired" root "m" sub
    let g = full provider
    retire provider
    equal "retired" false (isLive g)
    equal "sources outlive composition" (true, true) (isLive root, isLive sub)

// Flush reaches both sources, even when one fails.
do
    let rootDisk, root = disk [ "m" ] []
    let subDisk, sub = disk [] []
    let g = full (mount "flush" root "m" sub)
    ok "flush" (flush g)
    equal "both flushed" (1, 1) (rootDisk.Flushes, subDisk.Flushes)
    rootDisk.FlushOk <- false
    err "root flush fails" BackendError (flush g)
    equal "subtree still flushed" 2 subDisk.Flushes
    rootDisk.FlushOk <- true
    subDisk.FlushOk <- false
    err "subtree flush fails" BackendError (flush g)

// Backend names that are not single components never become paths.
do
    for bad in [ ""; "."; ".."; "x/y"; "/x"; "x\\y"; "x\000y" ] do
        let rootDisk, root = disk [ "m" ] []
        let subDisk, sub = disk [] []
        let g = full (mount "names" root "m" sub)
        subDisk.RawNames <- [ bad ]
        err (sprintf "graft name %A" bad) BackendError (list g "m")
        err (sprintf "quota walk %A" bad) BackendError (write g "m/f" (bytes "x"))
        subDisk.RawNames <- []
        rootDisk.RawNames <- [ bad ]
        err (sprintf "root name %A" bad) BackendError (list g "")

// Documents. The sources are real in-memory providers, which identify files and
// directories; Disk above does not, and stands for a store without that support.

/// Fresh in-memory provider with the given contents, plus a full grant on it.
let memory dirs files =
    let provider = createMemProvider ()
    let g = full provider
    for p in dirs do ok ("seed " + p) (mkdir g p)
    for p, s in files do ok ("seed " + p) (write g p (bytes s))
    provider, g

/// The operation must fail; which error is VfsScope's choice.
let fails label result =
    match result with
    | Ok _ -> failwithf "FAIL [%s]: expected an error, got Ok" label
    | Err (_: ScopeError) -> passed <- passed + 1

let andThen next result =
    match result with
    | Ok v -> next v
    | Err e -> Err e

/// Write from the start and commit. New contents are never shorter than the old.
let fill (s: string) draft =
    writeDraft draft 0L (bytes s)
    |> andThen (fun _ -> commitDraft draft)
    |> andThen (fun _ -> Ok ())
let edit doc s = beginDraft doc |> andThen (fill s)
let save target s = beginSave target |> andThen (fill s)
let openEdit label g path = ok (label + " open") (openDocument g 1L path ReadWrite)
let docText label doc = text (ok (label + " read") (readDocument doc 0L 1000))
let dead label doc =
    fails (label + " read") (readDocument doc 0L 1000)
    fails (label + " edit") (edit doc "overwritten by a dead document")

/// Replace an empty directory with a new one of the same name.
let recreate label g path =
    ok (label + " delete") (delete g path)
    ok (label + " mkdir") (mkdir g path)

// Edits and saves land in the source that owns the path, and nowhere else.
do
    let _, root = memory [ "m"; "c" ] [ "top", "top"; "m/f", "hidden" ]
    let _, sub = memory [ "d" ] [ "f", "sub" ]
    let g = full (mount "documents" root "m" sub)
    let grafted = openEdit "graft" g "m/f"
    let outside = openEdit "outside" g "top"
    equal "graft document" "sub" (docText "graft" grafted)
    equal "outside document" "top" (docText "outside" outside)
    ok "edit graft" (edit grafted "sub edited")
    ok "edit outside" (edit outside "top edited")
    equal "graft edit" "sub edited" (readText "read" sub "f")
    equal "outside edit" "top edited" (readText "read" root "top")
    equal "shadowed file untouched" "hidden" (readText "read" root "m/f")

    ok "save new" (openSaveTarget g 1L "m/d/new" CreateOnly |> andThen (fun t -> save t "created"))
    ok "save over" (openSaveTarget g 1L "m/f" ReplaceExisting |> andThen (fun t -> save t "sub replaced"))
    equal "created" "created" (readText "read" sub "d/new")
    equal "replaced" "sub replaced" (readText "read" sub "f")
    equal "shadowed file still untouched" "hidden" (readText "read" root "m/f")

    let caps = ok "capabilities" (documentCapabilities g "m/f")
    equal "graft capabilities" (true, true) (caps.ReadDocument, caps.EditDocument)

    // Open documents do not loosen the boundary.
    for move in [ rename; renameReplace ] do
        err "document in" Denied (move g "top" "m/top")
        err "document out" Denied (move g "m/f" "f")
    err "document over graft file" Denied (renameReplace g "top" "m/f")
    equal "sources kept" ("top edited", "sub replaced") (readText "read" root "top", readText "read" sub "f")

// A document follows its file while that stays visible on the same side.
do
    let fresh () =
        let _, root = memory [ "a"; "a/b"; "c" ] [ "top", "top" ]
        let _, sub = memory [ "d" ] [ "f", "sub" ]
        root, sub, full (mount "moves" root "a/b" sub)

    let root, sub, g = fresh ()
    let grafted = openEdit "graft" g "a/b/f"
    let outside = openEdit "outside" g "top"
    ok "move in subtree" (rename sub "f" "d/g")
    ok "move in root" (rename root "top" "c/top")
    ok "new file at old graft path" (write g "a/b/f" (bytes "other"))
    ok "new file at old root path" (write g "top" (bytes "other"))
    equal "graft followed" "sub" (docText "graft" grafted)
    equal "outside followed" "top" (docText "outside" outside)
    ok "edit moved graft" (edit grafted "sub moved")
    ok "edit moved outside" (edit outside "top moved")
    equal "moved graft edited" "sub moved" (readText "read" sub "d/g")
    equal "moved outside edited" "top moved" (readText "read" root "c/top")
    equal "old paths untouched" ("other", "other") (readText "read" sub "f", readText "read" root "top")

    // Hidden beneath the graft, beside a visible file of the same name.
    let root, sub, g = fresh ()
    let doc = openEdit "to hide" g "top"
    ok "hide" (rename root "top" "a/b/f")
    ok "new file at old path" (write root "top" (bytes "other"))
    dead "hidden" doc
    equal "hidden file untouched" "top" (readText "read" root "a/b/f")
    equal "visible namesake untouched" "sub" (readText "read" sub "f")
    equal "old path untouched" "other" (readText "read" root "top")

    // At the mount point, then at its ancestor.
    let root, _, g = fresh ()
    let doc = openEdit "to point" g "top"
    ok "remove point" (delete root "a/b")
    ok "move to point" (rename root "top" "a/b")
    dead "at mount point" doc
    equal "file at point untouched" "top" (readText "read" root "a/b")
    ok "leave point" (rename root "a/b" "top")
    ok "remove ancestor" (delete root "a")
    ok "move to ancestor" (rename root "top" "a")
    dead "at ancestor" doc
    equal "file at ancestor untouched" "top" (readText "read" root "a")

    // Saving never creates the reserved directories as files.
    let root, _, g = fresh ()
    for p in [ "a/b"; "a" ] do
        fails ("save over " + p) (openSaveTarget g 1L p ReplaceExisting |> andThen (fun t -> save t "x"))
        ok ("remove " + p) (delete root p)
        fails ("save as " + p) (openSaveTarget g 1L p CreateOnly |> andThen (fun t -> save t "x"))
        err (p + " not created") NotFound (stat root p)

// Losing the anchor kills grafted documents for good. The folder view returns
// with a new directory, documents opened before or after it do not.
do
    for silent in [ false; true ] do
        let label = if silent then "silent" else "observed"
        let _, root = memory [ "m" ] [ "top", "top" ]
        let _, sub = memory [] [ "f", "sub" ]
        let provider = mount label root "m" sub
        let g = full provider
        let doc = openEdit label g "m/f"
        let outside = openEdit (label + " outside") g "top"
        let target = ok "target" (openSaveTarget g 1L "m/new" CreateOnly)
        if silent then recreate label root "m"
        else
            ok "delete anchor" (delete root "m")
            dead "anchor missing" doc
            err "folder missing" NotFound (read g "m/f")
            ok "restore anchor" (mkdir root "m")
        dead (label + " replaced") doc
        fails (label + " save") (save target "x")
        fails (label + " reopen") (openDocument g 1L "m/f" ReadOnly)
        equal "folder view restored" "sub" (readText "read" g "m/f")
        equal "subtree entries" [| "f" |] (names "list" sub "")
        equal "nothing in the new directory" [||] (names "list" root "m")
        ok "outside edit" (edit outside "top edited")
        equal "outside unaffected" "top edited" (readText "read" root "top")
        let again = full (mount "remount" root "m" sub)
        ok "remounted edit" (edit (openEdit "remount" again "m/f") "sub edited")
        equal "remounted" "sub edited" (readText "read" sub "f")

    // The same for the directory the subtree grant is rooted at.
    let _, root = memory [ "m" ] []
    let _, parent = memory [ "s" ] [ "s/f", "sub" ]
    let sub = ok "narrow" (narrow parent 2L "s" ReadWrite quota 100)
    let doc = openEdit "subtree root" (full (mount "subtree root" root "m" sub)) "m/f"
    ok "keep file" (rename parent "s/f" "kept")
    recreate "subtree root" parent "s"
    ok "return file" (rename parent "kept" "s/f")
    dead "subtree root replaced" doc
    equal "file untouched" "sub" (readText "read" parent "s/f")

// A source without stable directories supports folders but no grafted documents.
do
    let _, memRoot = memory [ "m"; "c" ] [ "top", "top" ]
    let _, memSub = memory [] [ "f", "sub" ]
    let _, diskRoot = disk [ "m" ] []
    let _, diskSub = disk [] [ "f", "sub" ]
    let overDisk = full (mount "unstable root" diskRoot "m" memSub)
    let ofDisk = full (mount "unstable subtree" memRoot "m" diskSub)
    for g in [ overDisk; ofDisk ] do
        err "unsupported open" Unsupported (openDocument g 1L "m/f" ReadOnly)
        err "unsupported save" Unsupported (openSaveTarget g 1L "m/new" CreateOnly)
        err "unsupported anchor" Unsupported (captureDirectory g "m")
        err "unsupported ancestor anchor" Unsupported (captureDirectory g "")
        equal "folder read" "sub" (readText "read" g "m/f")
        ok "folder write" (write g "m/f" (bytes "sub"))
    equal "outside anchor supported" true ((ok "capture outside" (captureDirectory ofDisk "c")) ())
    ok "outside still supported" (edit (openEdit "outside" ofDisk "top") "top edited")
    equal "outside edited" "top edited" (readText "read" memRoot "top")

    // Nor through a further, fully supported layer placed inside.
    let _, diskMiddle = disk [ "x" ] []
    let middle = full (mount "unstable middle" memRoot "m" diskMiddle)
    let g = full (mount "over unstable" middle "m/x" memSub)
    err "unsupported beneath" Unsupported (openDocument g 1L "m/x/f" ReadOnly)

// Anchors compose: a document needs every directory its route passes through.
do
    let fresh () =
        let _, root = memory [ "a"; "a/b"; "c" ] [ "top", "top" ]
        let _, one = memory [ "x"; "y" ] [ "one", "1" ]
        let _, two = memory [] [ "two", "2" ]
        let l1 = full (mount "layer 1" root "a/b" one)
        root, one, two, l1

    let root, one, two, l1 = fresh ()
    let g = full (mount "layer 2" l1 "a/b/x" two)
    let inner = openEdit "inner" g "a/b/x/two"
    let middle = openEdit "middle" g "a/b/one"
    let outer = openEdit "outer" g "top"
    ok "edit inner" (edit inner "2 edited")
    ok "edit middle" (edit middle "1 edited")
    ok "edit outer" (edit outer "0 edited")
    equal "nested edits" ("2 edited", "1 edited", "0 edited")
        (readText "read" two "two", readText "read" one "one", readText "read" root "top")
    ok "move in middle" (rename one "one" "y/one")
    equal "middle followed" "1 edited" (docText "middle" middle)
    ok "hide in middle" (rename one "y/one" "x/two")
    dead "hidden by layer 2" middle
    ok "unhide" (rename one "x/two" "one")
    let middle = openEdit "middle again" g "a/b/one"
    recreate "inner anchor" one "x"
    dead "inner anchor replaced" inner
    equal "middle survives" "1 edited" (docText "middle" middle)
    recreate "outer anchor" root "a/b"
    dead "outer anchor replaced" middle
    equal "outer survives" "0 edited" (docText "outer" outer)
    equal "contents kept" ("2 edited", "1 edited") (readText "read" two "two", readText "read" one "one")

    // Replacing only the outermost directory reaches the innermost document.
    let root, _, two, l1 = fresh ()
    let inner = openEdit "deep loss" (full (mount "layer 2" l1 "a/b/x" two)) "a/b/x/two"
    recreate "outermost" root "a/b"
    dead "outermost replaced" inner

    // Mounted at the first mount point, and above it.
    let root, _, two, l1 = fresh ()
    let at = openEdit "at" (full (mount "at" l1 "a/b" two)) "a/b/two"
    let overAbove = full (mount "above" l1 "a" two)
    let above = openEdit "above" overAbove "a/two"
    recreate "shared point" root "a/b"
    dead "at replaced point" at
    dead "above replaced point" above
    equal "above folder view kept" "2" (readText "read" overAbove "a/two")

    // The captured anchors themselves. Ancestors of the mount point, up to the
    // root, stand only while the graft does.
    let root, one, _, l1 = fresh ()
    let capture path = ok ("capture " + path) (captureDirectory l1 path)
    let top, above, at, within, outside = capture "", capture "a", capture "a/b", capture "a/b/y", capture "c"
    let state () = [ top (); above (); at (); within (); outside () ]
    equal "all in place" [ true; true; true; true; true ] (state ())
    recreate "within" one "y"
    equal "directory in graft" [ true; true; true; false; true ] (state ())
    recreate "at" root "a/b"
    equal "mount point" [ false; false; false; false; true ] (state ())
    for p in [ ""; "a"; "a/b"; "a/b/x" ] do
        err (sprintf "no capture through a replaced point %A" p) Changed (captureDirectory l1 p)
    equal "outside recaptured" true ((capture "c") ())
    recreate "outside" root "c"
    equal "outside" [ false; false; false; false; false ] (state ())

    // Losing a nested mount point ends captures of every ancestor taken through
    // the outer mount, whether the loss is observed or silent.
    for silent in [ false; true ] do
        let label = if silent then "nested silent" else "nested observed"
        let root, one, two, l1 = fresh ()
        let g = full (mount label l1 "a/b/x" two)
        let capture grant path = ok (sprintf "%s capture %A" label path) (captureDirectory grant path)
        let through = [ ""; "a"; "a/b"; "a/b/x" ]
        let captured = through |> List.map (capture g)
        let sibling, outside = capture g "a/b/y", capture g "c"
        let below = [ ""; "a"; "a/b" ] |> List.map (capture l1)
        let state anchors = anchors |> List.map (fun (standing: unit -> bool) -> standing ())
        equal (label + " in place") [ true; true; true; true ] (state captured)
        let lost what =
            equal (label + what) [ false; false; false; false ] (state captured)
            for p in through do
                err (sprintf "%s%s recapture %A" label what p) Changed (captureDirectory g p)
            equal (label + what + " outside") (true, true) (sibling (), outside ())
            equal (label + what + " outside recaptured") [ true; true ]
                (state [ capture g "a/b/y"; capture g "c" ])
            equal (label + what + " layer below") [ true; true; true ] (state below)
        if silent then recreate label one "x"
        else
            ok (label + " delete") (delete one "x")
            lost " missing"
            ok (label + " mkdir") (mkdir one "x")
        lost " replaced"
        equal (label + " folder view") "2" (readText "read" g "a/b/x/two")

        // A new mount captures the new directory; the old captures stay dead.
        let again = full (mount (label + " remount") l1 "a/b/x" two)
        equal (label + " remounted") [ true; true; true; true ] (through |> List.map (capture again) |> state)
        lost " after remount"

        // Losing the outer mount point also ends what was only outside the inner.
        recreate (label + " outer") root "a/b"
        equal (label + " outer lost") [ false; false; false ] (state below)
        equal (label + " outer lost outside") (false, true) (sibling (), outside ())

// Editing needs write authority from the root at the mount point, the subtree,
// and the grant on the composition.
do
    let rootProvider, root = memory [ "m" ] [ "top", "top" ]
    let subProvider, sub = memory [] [ "f", "sub" ]
    let readOnly provider = ok "read-only" (issueRootGrant provider 2L "" ReadOnly quota 1000)
    let both = mount "both" root "m" sub
    for label, g in
        [ "read-only root", full (mount "root" (readOnly rootProvider) "m" sub)
          "read-only subtree", full (mount "subtree" root "m" (readOnly subProvider))
          "read-only composition", readOnly both ] do
        let viewed = ok (label + " view") (openDocument g 1L "m/f" ReadOnly)
        equal (label + " readable") "sub" (docText label viewed)
        err (label + " edit") Denied (openDocument g 1L "m/f" ReadWrite |> andThen (fun d -> edit d "denied"))
        err (label + " save") Denied (openSaveTarget g 1L "m/new" CreateOnly |> andThen (fun t -> save t "denied"))
        let caps = ok (label + " capabilities") (documentCapabilities g "m/f")
        equal (label + " capabilities") (true, false) (caps.ReadDocument, caps.EditDocument)
    let viewed = ok "view" (openDocument (full both) 1L "m/f" ReadOnly)
    fails "read-only document" (edit viewed "denied")
    equal "subtree unchanged" ([| "f" |], "sub") (names "list" sub "", readText "read" sub "f")

// Each lease on the route limits growth by itself, and a refusal changes nothing.
do
    let limited provider bytes = ok "limited" (issueRootGrant provider 3L "" ReadWrite bytes 1000)
    for label, innerQuota, outerQuota, topQuota in
        [ "inner source", 8L, quota, quota
          "outer source", quota, 8L, quota
          "composition", quota, quota, 8L ] do
        let _, root = memory [ "a"; "a/b" ] []
        let oneProvider, one = memory [ "x" ] [ "f", "12345" ]
        let _, two = memory [] []
        let l1 = limited (mount "inner" root "a/b" (limited oneProvider innerQuota)) outerQuota
        let g = limited (mount "outer" l1 "a/b/x" two) topQuota
        err (label + " edit") QuotaExceeded (edit (openEdit label g "a/b/f") "123456789")
        equal (label + " unchanged") "12345" (readText "read" one "f")
        err (label + " save") QuotaExceeded
            (openSaveTarget g 1L "a/b/new" CreateOnly |> andThen (fun t -> save t "1234"))
        equal (label + " no residue") [| "f"; "x" |] (names "list" one "")
        equal (label + " root untouched") [||] (names "list" root "a/b")

// Revocation ends exactly the documents that depend on the revoked grant.
do
    let _, root = memory [ "m" ] [ "top", "top" ]
    let _, source = memory [ "s" ] [ "s/f", "sub" ]
    let sub = ok "narrow source" (narrow source 2L "s" ReadWrite quota 100)
    let g = full (mount "revocation" root "m" sub)
    let child = ok "child" (narrow g 5L "m" ReadWrite quota 100)
    let sibling = ok "sibling" (narrow g 6L "m" ReadWrite quota 100)
    let viaParent = openEdit "parent" g "m/f"
    let viaChild = openEdit "child" child "f"
    let viaSibling = openEdit "sibling" sibling "f"
    let direct = openEdit "direct" source "s/f"
    equal "child document" "sub" (docText "child" viaChild)
    revoke child
    dead "revoked child" viaChild
    equal "parent and sibling live" ("sub", "sub") (docText "parent" viaParent, docText "sibling" viaSibling)
    revoke g
    dead "revoked parent" viaParent
    dead "child of revoked parent" viaSibling
    equal "source document lives" "sub" (docText "direct" direct)

    let other = openEdit "second" (full (mount "second" root "m" sub)) "m/f"
    revoke sub
    dead "revoked source" other
    equal "source parent lives" "sub" (docText "direct" direct)
    ok "source parent edits" (edit direct "sub edited")
    equal "source edited" "sub edited" (readText "read" source "s/f")

// Paths deeper than one path string: the components narrowed away come back
// when a moved document is placed in the composition.
do
    let _, root = memory [ "a"; "a/b" ] []
    let _, one = memory [] []
    let deep count = String.Join("/", Array.create count "d")
    for depth in 1 .. maxPathDepth do ok "deep mkdir" (mkdir one (deep depth))
    let below = ok "below" (narrow one 2L "d" ReadWrite quota 1000)
    ok "deep seed" (write below (deep (maxPathDepth - 1) + "/f") (bytes "deep"))
    let g = full (mount "deep" root "a/b" one)
    let inner = ok "inner" (narrow g 7L "a/b/d/d/d" ReadWrite quota 1000)
    let doc = openEdit "deep" inner (deep (maxPathDepth - 3) + "/f")
    ok "deep edit" (edit doc "deep edited")
    equal "deep edited" "deep edited" (readText "read" below (deep (maxPathDepth - 1) + "/f"))
    ok "deep move" (rename below (deep (maxPathDepth - 1) + "/f") "d/d/g")
    equal "deep followed" "deep edited" (docText "deep" doc)
    ok "deep moved edit" (edit doc "deep edited again")
    equal "deep moved edited" "deep edited again" (readText "read" inner "g")
    ok "leave the grant" (rename below "d/d/g" "g")
    dead "outside the grant" doc
    equal "outside the grant untouched" "deep edited again" (readText "read" one "d/g")

// Folder policies of both sources carry through layers.
do
    let guarded refused dirs =
        let provider, seed = memory dirs []
        ignore seed
        full (withFolderPolicy (fun segs -> String.Join("/", segs) <> refused) provider)
    let root = guarded "closed" [ "closed"; "open"; "a" ]
    let one = guarded "no" [ "no"; "yes"; "x" ]
    let two = guarded "" [ "dir" ]
    let l1 = full (mount "policy 1" root "a" one)
    let allowed g path expected = equal ("grant folder " + path) expected (canGrantFolder g path)
    for path, expected in [ "", true; "a", true; "a/yes", true; "a/no", false; "open", true; "closed", false ] do
        allowed l1 path expected
    let over = full (mount "policy over closed" root "closed" one)
    allowed over "closed" false
    allowed over "closed/yes" false
    let g = full (mount "policy 2" l1 "a/x" two)
    for path, expected in
        [ "a/no", false; "a/yes", true; "closed", false; "open", true
          "a/x", false; "a/x/dir", true
          // Granting an ancestor would grant the refused subtree root too.
          "a", false; "", false ] do
        allowed g path expected

printfn "PASS: VfsMount (%d checks)" passed

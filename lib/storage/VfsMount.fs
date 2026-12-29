module VfsMount

// Composes one existing grant (the subtree) over an existing directory of
// another grant (the root). The result is an ordinary provider: issue scoped
// grants on it, and pass those back to `mount` to layer further grafts.
//
// Every operation is forwarded through one of the two source grants, so their
// rights, quotas and liveness are checked by VfsScope at the time of the call.
// The mount point routes to the subtree only while the root still holds a
// directory there (the anchor). Otherwise grafted paths fail: they never fall
// back to the root, and listings show only what the root really holds. Content
// the graft shadows is unreachable here but still counts against the root quota.
//
// A graft is writable only where the subtree is and the root is at the mount
// point. The composition publishes this as its write policy, which VfsScope
// enforces on every mutation and further layers query through canWriteSegments.

open VfsScope

type private Place =
    | Malformed
    | Above              // proper ancestor of the mount point
    | At                 // the mount point itself
    | Within of string[] // relative to the subtree grant
    | Outside of string[] // relative to the root grant

type private Target =
    | Refused of ScopeError
    | Target of Grant * string

/// A name is safe to join only if it is exactly one canonical component.
let private validName (name: string) : bool =
    match VfsScope.validatePath false name with
    | Ok segs -> segs.Length = 1 && segs.[0] = name
    | Err _ -> false

let private validNames (segs: string[]) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < segs.Length do
        if not (validName segs.[i]) then ok <- false
        i <- i + 1
    ok

let private join (segs: string[]) (start: int) (count: int) : string =
    let mutable s = ""
    for i = start to start + count - 1 do
        if i > start then s <- s + "/"
        s <- s + segs.[i]
    s

let private sharedLength (a: string[]) (b: string[]) : int =
    let limit = min a.Length b.Length
    let mutable n = 0
    while n < limit && a.[n] = b.[n] do n <- n + 1
    n

let private locate (point: string[]) (segs: string[]) : Place =
    if not (validNames segs) then Malformed
    else
        let shared = sharedLength point segs
        if shared = point.Length then
            if segs.Length = shared then At
            else Within (Array.sub segs shared (segs.Length - shared))
        elif shared = segs.Length then Above
        else Outside segs

/// Walk `count` leading components by narrowing. VfsScope bounds the depth of
/// one path string, but layered mounts can legitimately be deeper than that.
/// Narrowing keeps the source lease as parent, so no authority is gained.
let private descend (grant: Grant) (segs: string[]) (count: int) : ScopeResult<Grant> =
    let mutable cur = grant
    let mutable start = 0
    let mutable failed : ScopeError option = None
    while start < count && failed.IsNone do
        let take = min maxPathDepth (count - start)
        match VfsScope.narrow cur (VfsScope.grantHolder cur) (join segs start take)
                (VfsScope.grantRights cur) (VfsScope.grantByteQuota cur) (VfsScope.grantEntryQuota cur) with
        | Ok next ->
            cur <- next
            start <- start + take
        | Err e -> failed <- Some e
    match failed with
    | Some e -> Err e
    | None -> Ok cur

let private resolve (grant: Grant) (segs: string[]) : Target =
    let skip = max 0 (segs.Length - maxPathDepth)
    match descend grant segs skip with
    | Err e -> Refused e
    | Ok g -> Target (g, join segs skip (segs.Length - skip))

/// Reject a listing holding any name that is not a single component: callers
/// append these names to paths, and dropping one would hide it from quotas.
let private checkEntries (result: ScopeResult<DirEntry[]>) : ScopeResult<DirEntry[]> =
    match result with
    | Err e -> Err e
    | Ok entries ->
        let mutable ok = true
        let mutable i = 0
        while ok && i < entries.Length do
            if not (validName entries.[i].Name) then ok <- false
            i <- i + 1
        if ok then Ok entries else Err BackendError

let private requireDir (grant: Grant) (path: string) : ScopeResult<unit> =
    match VfsScope.stat grant path with
    | Err e -> Err e
    | Ok s when s.Kind <> Dir -> Err NotDirectory
    | Ok _ -> Ok ()

/// Move within one source grant, so that its own atomic move applies.
let private moveWithin (replace: bool) (grant: Grant) (src: string[]) (dst: string[]) : ScopeResult<unit> =
    let skip = max 0 ((max src.Length dst.Length) - maxPathDepth)
    if skip >= src.Length || skip >= dst.Length || sharedLength src dst < skip then Err InvalidPath
    else
        match descend grant src skip with
        | Err e -> Err e
        | Ok g ->
            let oldPath = join src skip (src.Length - skip)
            let newPath = join dst skip (dst.Length - skip)
            if replace then VfsScope.renameReplace g oldPath newPath
            else VfsScope.rename g oldPath newPath

/// Graft `subtree` at the existing directory `path` relative to `root`.
/// `path` must be nonempty and canonical. Grants on the returned provider are
/// live only while both sources are. Moves across the boundary are Denied, as
/// is every mutation of the graft if the root is read-only at the mount point.
let mount (root: Grant) (path: string) (subtree: Grant) : ScopeResult<Provider> =
    let compose (point: string[]) : Provider =
        // Every grafted path resolves through here, so the anchor is checked
        // on each operation. A failed check is the result of the operation.
        let graft (rel: string[]) : Target =
            match requireDir root path with
            | Err e -> Refused e
            | Ok () -> resolve subtree rel

        let route (segs: string[]) : Target =
            match locate point segs with
            | Malformed -> Refused InvalidPath
            | Above -> resolve root segs
            | At -> graft [||]
            | Within rel -> graft rel
            | Outside rel -> resolve root rel

        // Authority at or beneath a path. It is asked of the sources each time
        // and never touches their stores.
        let mayWrite (segs: string[]) : bool =
            let graftWritable (rel: string[]) =
                VfsScope.canWriteSegments root point && VfsScope.canWriteSegments subtree rel
            match locate point segs with
            | Malformed -> false
            | Above -> VfsScope.canWriteSegments root segs
            | At -> graftWritable [||]
            | Within rel -> graftWritable rel
            | Outside rel -> VfsScope.canWriteSegments root rel

        // The mount point and its ancestors cannot be mutated. VfsScope has
        // already applied mayWrite to every path arriving here.
        let mutationTarget (segs: string[]) : Target =
            match locate point segs with
            | Malformed -> Refused InvalidPath
            | Above | At -> Refused Denied
            | Within rel -> graft rel
            | Outside rel -> resolve root rel

        let readTarget (segs: string[]) : Target =
            match route segs with
            | Target (_, "") -> Refused IsDirectory
            | target -> target

        let statPath (segs: string[]) : ScopeResult<Stat> =
            match route segs with
            | Refused e -> Err e
            | Target (g, p) -> VfsScope.stat g p

        let listPath (segs: string[]) : ScopeResult<DirEntry[]> =
            match route segs with
            | Refused e -> Err e
            | Target (g, p) -> checkEntries (VfsScope.list g p)

        let readFile (segs: string[]) : ScopeResult<byte[]> =
            match readTarget segs with
            | Refused e -> Err e
            | Target (g, p) -> VfsScope.read g p

        let readRange (segs: string[]) (offset: int64) (len: int) : ScopeResult<byte[]> =
            match readTarget segs with
            | Refused e -> Err e
            | Target (g, p) -> VfsScope.readRange g p offset len

        let writeFile (segs: string[]) (data: byte[]) : ScopeResult<unit> =
            match mutationTarget segs with
            | Refused e -> Err e
            | Target (g, p) -> VfsScope.write g p data

        let writeRange (segs: string[]) (offset: int64) (data: byte[]) : ScopeResult<int> =
            match mutationTarget segs with
            | Refused e -> Err e
            | Target (g, p) -> VfsScope.writeRange g p offset data

        let truncate (segs: string[]) (size: int64) : ScopeResult<unit> =
            match mutationTarget segs with
            | Refused e -> Err e
            | Target (g, p) -> VfsScope.truncate g p size

        let delete (segs: string[]) : ScopeResult<unit> =
            match mutationTarget segs with
            | Refused e -> Err e
            | Target (g, p) -> VfsScope.delete g p

        let mkdir (segs: string[]) : ScopeResult<unit> =
            match mutationTarget segs with
            | Refused e -> Err e
            | Target (g, p) -> VfsScope.mkdir g p

        let move (replace: bool) (src: string[]) (dst: string[]) : ScopeResult<unit> =
            match locate point src with
            | Malformed -> Err InvalidPath
            | Above | At -> Err Denied
            | Within a ->
                match locate point dst with
                | Within b ->
                    (match requireDir root path with
                     | Err e -> Err e
                     | Ok () -> moveWithin replace subtree a b)
                | Malformed -> Err InvalidPath
                | Above | At | Outside _ -> Err Denied
            | Outside a ->
                match locate point dst with
                | Outside b -> moveWithin replace root a b
                | Malformed -> Err InvalidPath
                | Above | At | Within _ -> Err Denied

        // Attempt both barriers even if the first fails.
        let flush () : bool =
            let rootDone = match VfsScope.flush root with Ok () -> true | Err _ -> false
            let subtreeDone = match VfsScope.flush subtree with Ok () -> true | Err _ -> false
            rootDone && subtreeDone

        let store : BackingStore =
            { Stat = statPath
              List = listPath
              ReadFile = readFile
              WriteFile = writeFile
              Delete = delete
              Mkdir = mkdir }
        VfsScope.createDurableProvider store (move false) truncate readRange writeRange (move true) flush
        |> VfsScope.withLiveness (fun () -> VfsScope.isLive root && VfsScope.isLive subtree)
        |> VfsScope.withWritePolicy mayWrite

    match VfsScope.validatePath false path with
    | Err e -> Err e
    | Ok point ->
        if join point 0 point.Length <> path then Err InvalidPath
        else
            match requireDir root path with
            | Err e -> Err e
            | Ok () ->
                match requireDir subtree "" with
                | Err e -> Err e
                | Ok () -> Ok (compose point)

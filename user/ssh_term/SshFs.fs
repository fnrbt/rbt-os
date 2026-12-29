module SshFs

// ============================================================================
// Capability-isolated remote filesystem layered over Sftp.Client (SFTP v3).
//
// No ambient authority and no global state: every Mount binds a live Sftp.Client
// session to a monotonic Lease chain carrying a canonical remote root path,
// read-only attenuation flag, and byte quota.
//
// - All caller paths must be strictly relative to the mounted root.
//   Leading '/', trailing '/', '//', '..', '\', NUL, control chars (< 0x20 or
//   >= 0x7F), segments > 255 bytes, and depth > 32 are unconditionally rejected.
// - Attenuation (attenuateReadOnly, attenuateSubdir, attenuateQuota) is
//   strictly monotonic and never escalates authority.
// - Revocation bumps the Lease generation token and immediately denies the
//   mount, any retained copy, and every derived view without disturbing sibling
//   or parent mounts.
// - Non-HOST_TEST builds export capRpcService ("SshFs/1") for Dinah shell,
//   WASI-P2, NT Powerbox, and native F# capability composition.
// - bootProbe () runs completely offline over an in-memory loopback SFTP v3
//   wire server for deterministic KVM boot verification.
//
// Confinement. The path checks here are lexical. SFTP v3 has no openat or
// O_NOFOLLOW, so STAT, LSTAT and REALPATH cannot prove that a later OPEN stays
// below a root: any component may be swapped in between. Only the server can
// enforce that. `mount` is therefore just a lexical view, while
// `mountServerRooted` is for a session the server was explicitly provisioned to
// confine. For such a session the server must guarantee that:
//   - no path ever leaves "/", through symlinks or otherwise, and no symlink is
//     followed in any component, including those below narrowed roots;
//   - directories already approved as narrowed roots are not redirected;
//   - OPEN with CREAT | EXCL is a real atomic exclusive create;
//   - its own quota holds if anything else writes to the tree, since usage
//     measured here is stale as soon as it was read.
// Only such sessions can provide documents or be exported over CapRpc, and
// narrowing a mount never changes which kind of session it belongs to.
//
// SFTP v3 gives directories no stable identity, so a document save cannot pin a
// parent below "/", however it was reached. Saves therefore only create direct
// children of the session root, through a mount that was not narrowed to a subdir.
//
// All calls on one client, through any mount, grant or open file, must be
// serialized by its owner.
// ============================================================================

[<Literal>]
let maxSegmentLen = 255

[<Literal>]
let maxPathDepth = 32

type DirEntry = {
    Name: string
    IsDir: bool
    Size: int64
    Permissions: uint32
    Mtime: uint32
}

type StatInfo = {
    IsDir: bool
    Size: int64
    Permissions: uint32
    Atime: uint32
    Mtime: uint32
}

type private Lease = {
    mutable Generation: int64
    RootSegs: string[]
    ReadOnly: bool
    MaxBytes: int64
    mutable Active: bool
    Parent: Lease option
}

type private Session = {
    Client: Sftp.Client
    /// The server itself confines this session to "/" (see the header).
    ServerRooted: bool
    mutable NextGen: int64
    mutable Closed: bool
}

type Mount = private {
    Session: Session
    Lease: Lease
    Generation: int64
}

// ============================================================================
// Path canonicalization and strict containment checks
// ============================================================================

let private concatSegs (prefix: string[]) (rel: string[]) : string[] =
    if prefix.Length = 0 then rel
    elif rel.Length = 0 then prefix
    else
        let out = Array.zeroCreate<string> (prefix.Length + rel.Length)
        for i = 0 to prefix.Length - 1 do out.[i] <- prefix.[i]
        for i = 0 to rel.Length - 1 do out.[prefix.Length + i] <- rel.[i]
        out

let private joinPosix (segs: string[]) : string =
    if segs.Length = 0 then "/"
    else
        let mutable s = ""
        for i = 0 to segs.Length - 1 do
            s <- s + "/" + segs.[i]
        s

let private copySlice (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private isSafeChar (c: int) : bool =
    c >= 32 && c < 127 && c <> 92 // printable ASCII excluding '\\'

/// Exactly one ordinary path component.
let private isSafeName (name: string) : bool =
    let mutable ok = name.Length > 0 && name.Length <= maxSegmentLen && name <> "." && name <> ".."
    let mutable i = 0
    while ok && i < name.Length do
        let c = int name.[i]
        if c = 47 || not (isSafeChar c) then ok <- false
        i <- i + 1
    ok

/// Canonicalize an absolute remote POSIX root path ("" treated as "/").
/// Rejects '..', '\', NUL, control chars, segments > 255, depth > 32.
let canonicalizeRoot (rootPath: string) : Result<string[], string> =
    let n = rootPath.Length
    if n = 0 then Ok [||]
    elif int rootPath.[0] <> 47 then Error "SSHFS rootPath must be absolute"
    else
        let buf = Array.zeroCreate<string> maxPathDepth
        let mutable count = 0
        let mutable pos = 0
        let mutable err : string option = None
        while err = None && pos < n do
            while pos < n && int rootPath.[pos] = 47 do pos <- pos + 1
            if pos < n then
                let start = pos
                while err = None && pos < n && int rootPath.[pos] <> 47 do
                    if not (isSafeChar (int rootPath.[pos])) then
                        err <- Some "SSHFS rootPath contains forbidden character"
                    pos <- pos + 1
                if err = None then
                    let segLen = pos - start
                    if segLen > maxSegmentLen then
                        err <- Some "SSHFS rootPath segment too long"
                    else
                        let seg = rootPath.Substring(start, segLen)
                        if seg = ".." then
                            err <- Some "SSHFS rootPath must not contain '..'"
                        elif seg = "." then
                            ()
                        elif count >= maxPathDepth then
                            err <- Some "SSHFS rootPath exceeds maximum depth"
                        else
                            buf.[count] <- seg
                            count <- count + 1
        match err with
        | Some e -> Error e
        | None ->
            let out = Array.zeroCreate<string> count
            for i = 0 to count - 1 do out.[i] <- buf.[i]
            Ok out

/// Strictly validate and normalize a relative path within a mounted root.
/// Rejects leading '/', trailing '/', '//', '..', '\', NUL, control chars,
/// DEL, segments > 255 bytes, and depth > 32. Normalizes '.' segments.
let validateRelPath (allowRoot: bool) (path: string) : Result<string[], string> =
    let n = path.Length
    if n = 0 then
        if allowRoot then Ok [||] else Error "SSHFS empty path denied"
    elif int path.[0] = 47 then
        Error "SSHFS absolute path escape denied"
    elif int path.[n - 1] = 47 then
        Error "SSHFS trailing slash denied"
    else
        let buf = Array.zeroCreate<string> maxPathDepth
        let mutable count = 0
        let mutable pos = 0
        let mutable err : string option = None
        while err = None && pos < n do
            let start = pos
            while err = None && pos < n && int path.[pos] <> 47 do
                if not (isSafeChar (int path.[pos])) then
                    err <- Some "SSHFS forbidden character in path"
                pos <- pos + 1
            if err = None then
                let segLen = pos - start
                if segLen <= 0 then
                    err <- Some "SSHFS empty path segment denied"
                elif segLen > maxSegmentLen then
                    err <- Some "SSHFS path segment too long"
                else
                    let seg = path.Substring(start, segLen)
                    if seg = ".." then
                        err <- Some "SSHFS path traversal ('..') denied"
                    elif seg = "." then
                        ()
                    elif count >= maxPathDepth then
                        err <- Some "SSHFS path exceeds maximum depth"
                    else
                        buf.[count] <- seg
                        count <- count + 1
                if err = None && pos < n then
                    pos <- pos + 1
                    if pos >= n || int path.[pos] = 47 then
                        err <- Some "SSHFS duplicate slash denied"
        match err with
        | Some e -> Error e
        | None ->
            if count = 0 then
                if allowRoot then Ok [||] else Error "SSHFS root path not allowed for this operation"
            else
                let out = Array.zeroCreate<string> count
                for i = 0 to count - 1 do out.[i] <- buf.[i]
                Ok out

let private startsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < prefix.Length do
            if s.[i] <> prefix.[i] then same <- false
            i <- i + 1
        same

let private isNoSuchFileErr (err: string) : bool =
    startsWith err "SFTP status 2 ("

// ============================================================================
// Lease chain checks (generation-safe revocation + monotonic narrowing)
// ============================================================================

let private nextGeneration (session: Session) : int64 =
    let g = session.NextGen
    session.NextGen <- g + 1L
    g

let private chainActive (lease: Lease) : bool =
    let mutable active = true
    let mutable cur = Some lease
    let mutable stop = false
    while not stop do
        match cur with
        | None -> stop <- true
        | Some l ->
            if not l.Active then
                active <- false
                stop <- true
            else
                cur <- l.Parent
    active

let isLive (m: Mount) : bool =
    not m.Session.Closed &&
    not m.Session.Client.Closed &&
    m.Lease.Active &&
    m.Generation = m.Lease.Generation &&
    chainActive m.Lease

let isReadOnly (m: Mount) : bool =
    let mutable ro = false
    let mutable cur = Some m.Lease
    let mutable stop = false
    while not stop do
        match cur with
        | None -> stop <- true
        | Some l ->
            if l.ReadOnly then
                ro <- true
                stop <- true
            else
                cur <- l.Parent
    ro

let effectiveMaxBytes (m: Mount) : int64 =
    let mutable cap = m.Lease.MaxBytes
    let mutable cur = m.Lease.Parent
    let mutable stop = false
    while not stop do
        match cur with
        | None -> stop <- true
        | Some l ->
            if l.MaxBytes < cap then cap <- l.MaxBytes
            cur <- l.Parent
    cap

let mountRoot (m: Mount) : string = joinPosix m.Lease.RootSegs

let private requireLive (m: Mount) : Result<unit, string> =
    if isLive m then Ok () else Error "SSHFS capability revoked"

let private requireWritable (m: Mount) : Result<unit, string> =
    if not (isLive m) then Error "SSHFS capability revoked"
    elif isReadOnly m then Error "SSHFS read-only capability"
    else Ok ()

let private toStatInfo (a: Sftp.FileAttrs) : StatInfo =
    {
        IsDir = Sftp.isDir a
        Size = if Sftp.hasSize a && a.Size <= uint64 0x7FFFFFFFFFFFFFFFL then int64 a.Size else 0L
        Permissions = a.Permissions
        Atime = a.Atime
        Mtime = a.Mtime
    }

let private sortEntries (entries: DirEntry[]) : unit =
    // Simple insertion sort (no BCL comparer dependency, deterministic order).
    for i = 1 to entries.Length - 1 do
        let key = entries.[i]
        let mutable j = i - 1
        while j >= 0 && entries.[j].Name > key.Name do
            entries.[j + 1] <- entries.[j]
            j <- j - 1
        entries.[j + 1] <- key

let private verifyRemoteDir (client: Sftp.Client) (segs: string[]) : Result<unit, string> =
    match Sftp.stat client (joinPosix segs) with
    | Error e -> Error e
    | Ok attrs ->
        if Sftp.isDir attrs then Ok ()
        else Error "SSHFS path is not a directory"

/// The size of a regular file, if the server reported both kind and size.
let private regularSize (a: Sftp.FileAttrs) : int64 option =
    if Sftp.isFile a && Sftp.hasSize a && a.Size <= uint64 0x7FFFFFFFFFFFFFFFL then Some (int64 a.Size)
    else None

// List a directory without "." and "..". One entry with an unsafe name, that is
// neither a directory nor a regular file, or whose size is unknown fails the
// whole listing: hiding it would falsify quota accounting.
let private listEntries (client: Sftp.Client) (segs: string[]) : Result<DirEntry[], string> =
    match Sftp.listDir client (joinPosix segs) with
    | Error e -> Error e
    | Ok raw ->
        let tmp = Array.zeroCreate<DirEntry> raw.Length
        let mutable count = 0
        let mutable err : string option = None
        let mutable i = 0
        while err = None && i < raw.Length do
            let e = raw.[i]
            if e.Filename <> "." && e.Filename <> ".." then
                let dir = Sftp.isDir e.Attrs
                let size = if dir then Some 0L else regularSize e.Attrs
                match size with
                | _ when not (isSafeName e.Filename) -> err <- Some "SSHFS unsafe directory entry name"
                | None -> err <- Some "SSHFS unsupported directory entry"
                | Some bytes ->
                    let entry : DirEntry = {
                        Name = e.Filename
                        IsDir = dir
                        Size = bytes
                        Permissions = e.Attrs.Permissions
                        Mtime = e.Attrs.Mtime
                    }
                    tmp.[count] <- entry
                    count <- count + 1
            i <- i + 1
        match err with
        | Some e -> Error e
        | None -> Ok (Array.sub tmp 0 count)

// Explicit-stack traversal computing authoritative remote byte usage for a subtree.
let private measureSubtreeBytes (client: Sftp.Client) (rootSegs: string[]) : Result<int64, string> =
    let mutable stack = Array.zeroCreate<string[]> 16
    stack.[0] <- rootSegs
    let mutable sp = 1
    let mutable used = 0L
    let mutable err : string option = None
    while sp > 0 && err = None do
        sp <- sp - 1
        let dirSegs = stack.[sp]
        if dirSegs.Length - rootSegs.Length > maxPathDepth then
            err <- Some "SSHFS subtree exceeds maximum depth"
        else
            match listEntries client dirSegs with
            | Error e -> err <- Some e
            | Ok entries ->
                let mutable i = 0
                while err = None && i < entries.Length do
                    let e = entries.[i]
                    if e.IsDir then
                        if sp >= stack.Length then
                            let grown = Array.zeroCreate<string[]> (stack.Length * 2)
                            for j = 0 to stack.Length - 1 do grown.[j] <- stack.[j]
                            stack <- grown
                        stack.[sp] <- concatSegs dirSegs [| e.Name |]
                        sp <- sp + 1
                    elif e.Size > 0x7FFFFFFFFFFFFFFFL - used then
                        err <- Some "SSHFS subtree size overflow"
                    else
                        used <- used + e.Size
                    i <- i + 1
    match err with
    | Some e -> Error e
    | None -> Ok used

let private checkQuotaChain (client: Sftp.Client) (lease: Lease) (deltaBytes: int64) : Result<unit, string> =
    let mutable cur = Some lease
    let mutable err : string option = None
    let mutable stop = false
    while not stop && err = None do
        match cur with
        | None -> stop <- true
        | Some l ->
            match measureSubtreeBytes client l.RootSegs with
            | Error e -> err <- Some e
            | Ok used ->
                if deltaBytes > 0L && used > l.MaxBytes - deltaBytes then
                    err <- Some "SSHFS byte quota exceeded"
                elif deltaBytes <= 0L && used + deltaBytes > l.MaxBytes then
                    err <- Some "SSHFS byte quota exceeded"
                else
                    cur <- l.Parent
    match err with
    | Some e -> Error e
    | None -> Ok ()

// ============================================================================
// Public capability API
// ============================================================================

let private mountSession (serverRooted: bool) (rootSegs: string[]) (maxBytes: int64) (readOnly: bool) (client: Sftp.Client) : Result<Mount, string> =
    if maxBytes < 0L then Error "SSHFS maxBytes must be non-negative"
    elif client.Closed then Error "SSHFS SFTP client is closed"
    else
        match verifyRemoteDir client rootSegs with
        | Error e -> Error e
        | Ok () ->
            let session = { Client = client; ServerRooted = serverRooted; NextGen = 1L; Closed = false }
            let gen = nextGeneration session
            let lease = {
                Generation = gen
                RootSegs = rootSegs
                ReadOnly = readOnly
                MaxBytes = maxBytes
                Active = true
                Parent = None
            }
            Ok { Session = session; Lease = lease; Generation = gen }

/// Mount a remote directory over an initialized SFTP v3 client. The root is only
/// lexical, so this mount and every view of it can neither provide documents nor
/// be exported over CapRpc, whatever the path.
let mount (rootPath: string) (maxBytes: int64) (readOnly: bool) (client: Sftp.Client) : Result<Mount, string> =
    match canonicalizeRoot rootPath with
    | Error e -> Error e
    | Ok rootSegs -> mountSession false rootSegs maxBytes readOnly client

/// Trusted setup: mount "/" of a session that the server was explicitly
/// provisioned to confine, as described in the header. Nothing here can verify
/// that, so the caller vouches for it. Expose less with the attenuate functions.
let mountServerRooted (maxBytes: int64) (readOnly: bool) (client: Sftp.Client) : Result<Mount, string> =
    mountSession true [||] maxBytes readOnly client

/// Derive a monotonically narrowed read-only view of this mount.
let attenuateReadOnly (m: Mount) : Result<Mount, string> =
    match requireLive m with
    | Error e -> Error e
    | Ok () ->
        let gen = nextGeneration m.Session
        let lease = {
            Generation = gen
            RootSegs = m.Lease.RootSegs
            ReadOnly = true
            MaxBytes = effectiveMaxBytes m
            Active = true
            Parent = Some m.Lease
        }
        Ok { Session = m.Session; Lease = lease; Generation = gen }

/// Derive a monotonically narrowed view rooted at a subdirectory below this mount.
let attenuateSubdir (subPath: string) (m: Mount) : Result<Mount, string> =
    match requireLive m with
    | Error e -> Error e
    | Ok () ->
        match validateRelPath true subPath with
        | Error e -> Error e
        | Ok relSegs ->
            let childSegs = concatSegs m.Lease.RootSegs relSegs
            let checkedDir =
                if childSegs.Length > maxPathDepth then Error "SSHFS path exceeds maximum depth"
                else verifyRemoteDir m.Session.Client childSegs
            match checkedDir with
            | Error e -> Error e
            | Ok () ->
                let gen = nextGeneration m.Session
                let lease = {
                    Generation = gen
                    RootSegs = childSegs
                    ReadOnly = isReadOnly m
                    MaxBytes = effectiveMaxBytes m
                    Active = true
                    Parent = Some m.Lease
                }
                Ok { Session = m.Session; Lease = lease; Generation = gen }

/// Derive a monotonically narrowed view with a smaller or equal byte quota.
let attenuateQuota (maxBytes: int64) (m: Mount) : Result<Mount, string> =
    match requireLive m with
    | Error e -> Error e
    | Ok () ->
        let curCap = effectiveMaxBytes m
        if maxBytes < 0L || maxBytes > curCap then
            Error "SSHFS cannot escalate byte quota"
        else
            let gen = nextGeneration m.Session
            let lease = {
                Generation = gen
                RootSegs = m.Lease.RootSegs
                ReadOnly = isReadOnly m
                MaxBytes = maxBytes
                Active = true
                Parent = Some m.Lease
            }
            Ok { Session = m.Session; Lease = lease; Generation = gen }

/// Immediately revoke this mount and all views derived from it.
/// Sibling and parent mounts remain unaffected.
let revoke (m: Mount) : unit =
    m.Lease.Active <- false
    m.Lease.Generation <- nextGeneration m.Session

/// List entries in a directory relative to the mounted root (excludes "." and "..").
let listDir (m: Mount) (path: string) : Result<DirEntry[], string> =
    match requireLive m with
    | Error e -> Error e
    | Ok () ->
        match validateRelPath true path with
        | Error e -> Error e
        | Ok relSegs ->
            match listEntries m.Session.Client (concatSegs m.Lease.RootSegs relSegs) with
            | Error e -> Error e
            | Ok entries ->
                sortEntries entries
                Ok entries

/// Stat a file or directory relative to the mounted root.
let stat (m: Mount) (path: string) : Result<StatInfo, string> =
    match requireLive m with
    | Error e -> Error e
    | Ok () ->
        match validateRelPath true path with
        | Error e -> Error e
        | Ok relSegs ->
            let target = joinPosix (concatSegs m.Lease.RootSegs relSegs)
            match Sftp.stat m.Session.Client target with
            | Error e -> Error e
            | Ok attrs -> Ok (toStatInfo attrs)

/// Read an entire file relative to the mounted root, bounded by maxBytes.
let readFile (m: Mount) (path: string) : Result<byte[], string> =
    match requireLive m with
    | Error e -> Error e
    | Ok () ->
        match validateRelPath false path with
        | Error e -> Error e
        | Ok relSegs ->
            let target = joinPosix (concatSegs m.Lease.RootSegs relSegs)
            let cap = effectiveMaxBytes m
            match Sftp.stat m.Session.Client target with
            | Error e -> Error e
            | Ok attrs when Sftp.isDir attrs -> Error "SSHFS path is a directory"
            | Ok _ -> Sftp.readAll m.Session.Client target cap

/// Write (create or truncate/replace) a file relative to the mounted root,
/// enforcing read-only attenuation and subtree byte quota across the lease chain.
let writeFile (m: Mount) (path: string) (data: byte[]) : Result<unit, string> =
    match requireWritable m with
    | Error e -> Error e
    | Ok () ->
        match validateRelPath false path with
        | Error e -> Error e
        | Ok relSegs ->
            let cap = effectiveMaxBytes m
            if int64 data.Length > cap then Error "SSHFS byte quota exceeded"
            else
                let target = joinPosix (concatSegs m.Lease.RootSegs relSegs)
                let oldSizeRes =
                    match Sftp.stat m.Session.Client target with
                    | Ok attrs when Sftp.isDir attrs -> Error "SSHFS path is a directory"
                    | Ok attrs ->
                        let sz = if Sftp.hasSize attrs && attrs.Size <= uint64 0x7FFFFFFFFFFFFFFFL then int64 attrs.Size else 0L
                        Ok sz
                    | Error e when isNoSuchFileErr e -> Ok 0L
                    | Error e -> Error e
                match oldSizeRes with
                | Error e -> Error e
                | Ok oldSize ->
                    let delta = int64 data.Length - oldSize
                    match checkQuotaChain m.Session.Client m.Lease delta with
                    | Error e -> Error e
                    | Ok () -> Sftp.writeAll m.Session.Client target data

/// Create a directory relative to the mounted root.
let mkdir (m: Mount) (path: string) : Result<unit, string> =
    match requireWritable m with
    | Error e -> Error e
    | Ok () ->
        match validateRelPath false path with
        | Error e -> Error e
        | Ok relSegs ->
            let target = joinPosix (concatSegs m.Lease.RootSegs relSegs)
            Sftp.mkdir m.Session.Client target Sftp.emptyAttrs

/// Remove a file or empty directory relative to the mounted root.
let remove (m: Mount) (path: string) : Result<unit, string> =
    match requireWritable m with
    | Error e -> Error e
    | Ok () ->
        match validateRelPath false path with
        | Error e -> Error e
        | Ok relSegs ->
            let target = joinPosix (concatSegs m.Lease.RootSegs relSegs)
            match Sftp.stat m.Session.Client target with
            | Error e -> Error e
            | Ok attrs when Sftp.isDir attrs -> Sftp.rmdir m.Session.Client target
            | Ok _ -> Sftp.remove m.Session.Client target

/// Rename a file or directory strictly within the mounted root.
let rename (m: Mount) (oldPath: string) (newPath: string) : Result<unit, string> =
    match requireWritable m with
    | Error e -> Error e
    | Ok () ->
        match validateRelPath false oldPath with
        | Error e -> Error e
        | Ok oldSegs ->
            match validateRelPath false newPath with
            | Error e -> Error e
            | Ok newSegs ->
                let src = joinPosix (concatSegs m.Lease.RootSegs oldSegs)
                let dst = joinPosix (concatSegs m.Lease.RootSegs newSegs)
                Sftp.rename m.Session.Client src dst

// ============================================================================
// Scoped document provider
//
// SFTP v3 has no file identity, revision or conditional replace, so a remote
// file can be opened live, imported as a local copy, or created directly below
// the session root. It cannot back a Document, a replacing save or a save into a
// subdirectory, and nothing here pretends otherwise.
// ============================================================================

// Largest byte[] the .NET host can allocate.
[<Literal>]
let private maxCopyBytes = 0x7FFFFFC7L

// Mount root plus provider path. Narrowed grants have no depth limit of their own.
[<Literal>]
let private maxRemoteDepth = 64

/// Why an operation on this mount failed. A dead mount or transport explains
/// any other error.
let private scopeFailure (m: Mount) (msg: string) : VfsScope.ScopeError =
    if not (isLive m) then VfsScope.Revoked
    elif isNoSuchFileErr msg then VfsScope.NotFound
    elif startsWith msg "SFTP status 3 (" then VfsScope.Denied
    elif startsWith msg "SSHFS read-only" then VfsScope.Denied
    elif startsWith msg "SSHFS byte quota exceeded" then VfsScope.QuotaExceeded
    else VfsScope.BackendError

/// Map a provider path to the remote path below the mount root.
let private scopeTarget (m: Mount) (segs: string[]) : VfsScope.ScopeResult<string> =
    let mutable valid = segs.Length <= maxRemoteDepth - m.Lease.RootSegs.Length
    let mutable i = 0
    while valid && i < segs.Length do
        if not (isSafeName segs.[i]) then valid <- false
        i <- i + 1
    if not (isLive m) then VfsScope.Err VfsScope.Revoked
    elif not valid then VfsScope.Err VfsScope.InvalidPath
    else VfsScope.Ok (joinPosix (concatSegs m.Lease.RootSegs segs))

let private fileTarget (m: Mount) (segs: string[]) : VfsScope.ScopeResult<string> =
    if segs.Length = 0 then VfsScope.Err VfsScope.IsDirectory else scopeTarget m segs

let private scopeStat (m: Mount) (segs: string[]) : VfsScope.ScopeResult<VfsScope.Stat> =
    match scopeTarget m segs with
    | VfsScope.Err e -> VfsScope.Err e
    | VfsScope.Ok target ->
        match Sftp.lstat m.Session.Client target with
        | Error e -> VfsScope.Err (scopeFailure m e)
        | Ok _ when not (isLive m) -> VfsScope.Err VfsScope.Revoked
        | Ok attrs ->
            if Sftp.isDir attrs then
                let result : VfsScope.Stat = { Kind = VfsScope.Dir; Size = 0L }
                VfsScope.Ok result
            else
                match regularSize attrs with
                | None -> VfsScope.Err VfsScope.BackendError
                | Some size ->
                    let result : VfsScope.Stat = { Kind = VfsScope.File; Size = size }
                    VfsScope.Ok result

let private scopeEntry (e: DirEntry) : VfsScope.DirEntry =
    let kind = if e.IsDir then VfsScope.Dir else VfsScope.File
    let entry : VfsScope.DirEntry = { Name = e.Name; Kind = kind; Size = e.Size }
    entry

let private scopeList (m: Mount) (segs: string[]) : VfsScope.ScopeResult<VfsScope.DirEntry[]> =
    match scopeTarget m segs with
    | VfsScope.Err e -> VfsScope.Err e
    | VfsScope.Ok _ ->
        match listEntries m.Session.Client (concatSegs m.Lease.RootSegs segs) with
        | Ok entries ->
            if isLive m then VfsScope.Ok (Array.map scopeEntry entries)
            else VfsScope.Err VfsScope.Revoked
        | Error msg ->
            match scopeFailure m msg with
            | VfsScope.BackendError ->
                // SFTP v3 reports "not a directory" as a plain failure.
                match scopeStat m segs with
                | VfsScope.Ok s when s.Kind = VfsScope.File -> VfsScope.Err VfsScope.NotDirectory
                | _ -> VfsScope.Err VfsScope.BackendError
            | e -> VfsScope.Err e

/// One open server handle, never visible outside this module.
type private RemoteFile = {
    Owner: Mount
    RemoteHandle: byte[]
    /// Cheap check of the grants and capabilities behind this use.
    StillLive: unit -> bool
    mutable HandleOpen: bool
}

let private remoteFile (m: Mount) (stillLive: unit -> bool) (handle: byte[]) : RemoteFile =
    { Owner = m; RemoteHandle = handle; StillLive = stillLive; HandleOpen = true }

/// Checked before and after every request, so nothing learned by a request that
/// outlived its authority is returned.
let private remoteProblem (f: RemoteFile) : VfsScope.ScopeError option =
    if not f.HandleOpen then Some VfsScope.Closed
    elif not (isLive f.Owner && f.StillLive ()) then Some VfsScope.Revoked
    else None

/// Send CLOSE at most once, even after revocation. True only if it succeeded now.
let private closeRemote (f: RemoteFile) : bool =
    if not f.HandleOpen then false
    else
        f.HandleOpen <- false
        match Sftp.closeHandle f.Owner.Session.Client f.RemoteHandle with
        | Ok () -> true
        | Error _ -> false

/// Current size of the opened object, which must be a regular file within the
/// mount's byte limit.
let private remoteSize (f: RemoteFile) : VfsScope.ScopeResult<int64> =
    match remoteProblem f with
    | Some e -> VfsScope.Err e
    | None ->
        let reply = Sftp.fstat f.Owner.Session.Client f.RemoteHandle
        match remoteProblem f with
        | Some e -> VfsScope.Err e
        | None ->
            match reply with
            | Error e -> VfsScope.Err (scopeFailure f.Owner e)
            | Ok attrs when Sftp.isDir attrs -> VfsScope.Err VfsScope.IsDirectory
            | Ok attrs ->
                match regularSize attrs with
                | None -> VfsScope.Err VfsScope.BackendError
                | Some size when size > effectiveMaxBytes f.Owner -> VfsScope.Err VfsScope.QuotaExceeded
                | Some size -> VfsScope.Ok size

/// Read until `limit` bytes or EOF. The buffer grows with the bytes received,
/// never with a size the server claims. Any failure discards the partial data.
let private readRemote (f: RemoteFile) (offset: int64) (limit: int64) : VfsScope.ScopeResult<byte[]> =
    let maxBytes = effectiveMaxBytes f.Owner
    let mutable buf : byte[] = [||]
    let mutable got = 0
    let mutable atEnd = false
    let mutable err = remoteProblem f
    while err = None && not atEnd && int64 got < limit do
        let want = min (int64 Sftp.maxReadChunk) (limit - int64 got)
        let reply = Sftp.readChunk f.Owner.Session.Client f.RemoteHandle (uint64 offset + uint64 got) (uint32 want)
        match remoteProblem f with
        | Some e -> err <- Some e
        | None ->
            match reply with
            | Error e -> err <- Some (scopeFailure f.Owner e)
            | Ok chunk when chunk.Length = 0 -> atEnd <- true
            | Ok chunk ->
                let total = int64 got + int64 chunk.Length
                if offset > maxBytes - total then err <- Some VfsScope.QuotaExceeded
                elif total > maxCopyBytes then err <- Some VfsScope.BackendError
                else
                    if total > int64 buf.Length then
                        let doubled = min maxCopyBytes (int64 buf.Length * 2L)
                        let grown = Array.zeroCreate<byte> (int (max total doubled))
                        copySlice buf 0 grown 0 got
                        buf <- grown
                    copySlice chunk 0 buf got chunk.Length
                    got <- int total
    match err with
    | Some e -> VfsScope.Err e
    | None -> VfsScope.Ok (if got = buf.Length then buf else Array.sub buf 0 got)

/// Open an existing regular file for reading, and report its size.
let private openRemote (m: Mount) (stillLive: unit -> bool) (segs: string[]) : VfsScope.ScopeResult<struct (RemoteFile * int64)> =
    match fileTarget m segs with
    | VfsScope.Err e -> VfsScope.Err e
    | VfsScope.Ok _ when not (stillLive ()) -> VfsScope.Err VfsScope.Revoked
    | VfsScope.Ok target ->
        match Sftp.openFile m.Session.Client target Sftp.SSH_FXF_READ Sftp.emptyAttrs with
        | Error e -> VfsScope.Err (scopeFailure m e)
        | Ok handle ->
            let file = remoteFile m stillLive handle
            match remoteSize file with
            | VfsScope.Ok size -> VfsScope.Ok (struct (file, size))
            | VfsScope.Err e ->
                closeRemote file |> ignore
                VfsScope.Err e

let private openLive (m: Mount) (stillLive: unit -> bool) (segs: string[]) : VfsScope.ScopeResult<VfsScope.LiveFile> =
    match openRemote m stillLive segs with
    | VfsScope.Err e -> VfsScope.Err e
    | VfsScope.Ok (struct (file, _)) ->
        let live : VfsScope.LiveFile = {
            SizeNow = (fun () -> remoteSize file)
            ReadAt = (fun offset count ->
                if offset < 0L || count < 0 then VfsScope.Err VfsScope.InvalidRange
                else readRemote file offset (int64 count))
            Release = (fun () -> closeRemote file |> ignore)
        }
        VfsScope.Ok live

/// Copy a whole file through a handle of its own. The copy no longer changes, but
/// it is not a snapshot: a file written during the copy may be mixed. One whose
/// length does not match at the end is refused.
let private importRemote (m: Mount) (stillLive: unit -> bool) (segs: string[]) (maxBytes: int) : VfsScope.ScopeResult<byte[]> =
    if maxBytes < 0 then VfsScope.Err VfsScope.InvalidRange
    else
        match openRemote m stillLive segs with
        | VfsScope.Err e -> VfsScope.Err e
        | VfsScope.Ok (struct (file, size)) ->
            let limit = int64 maxBytes
            let copied : VfsScope.ScopeResult<byte[]> =
                if size > limit then VfsScope.Err VfsScope.QuotaExceeded
                else
                    // One byte more than allowed, to notice a file that is too long.
                    match readRemote file 0L (limit + 1L) with
                    | VfsScope.Err e -> VfsScope.Err e
                    | VfsScope.Ok data when int64 data.Length > limit -> VfsScope.Err VfsScope.QuotaExceeded
                    | VfsScope.Ok data ->
                        match remoteSize file with
                        | VfsScope.Err e -> VfsScope.Err e
                        | VfsScope.Ok now when now <> int64 data.Length -> VfsScope.Err VfsScope.Changed
                        | VfsScope.Ok _ -> VfsScope.Ok data
            let closed = closeRemote file
            match copied with
            | VfsScope.Err e -> VfsScope.Err e
            | VfsScope.Ok _ when not (isLive m && stillLive ()) -> VfsScope.Err VfsScope.Revoked
            | VfsScope.Ok _ when not closed -> VfsScope.Err VfsScope.BackendError
            | VfsScope.Ok data -> VfsScope.Ok data

/// Ranges must be ordered, disjoint and within the final length.
let private isValidPatch (patch: VfsScope.DraftPatch) : bool =
    let mutable valid = patch.FinalLength >= 0L
    let mutable last = 0L
    let mutable i = 0
    while valid && i < patch.Ranges.Length do
        let range = patch.Ranges.[i]
        let len = int64 range.Bytes.Length
        if range.Offset < last || range.Offset > patch.FinalLength - len then valid <- false
        else last <- range.Offset + len
        i <- i + 1
    valid

/// One WRITE, reporting whether it succeeded with its authority still intact.
let private writeRemote (f: RemoteFile) (offset: int64) (data: byte[]) (dataOff: int) (len: int) : bool =
    match Sftp.writeChunk f.Owner.Session.Client f.RemoteHandle (uint64 offset) data dataOff len with
    | Error _ -> false
    | Ok () -> (remoteProblem f).IsNone

/// Fill a file that was just created. Bytes never written read as zero in SFTP
/// v3, so only the ranges are sent, and a last zero byte if the file ends in a gap.
let private writePatch (f: RemoteFile) (patch: VfsScope.DraftPatch) : bool =
    let mutable ok = (remoteProblem f).IsNone
    let mutable length = 0L
    let mutable i = 0
    while ok && i < patch.Ranges.Length do
        let range = patch.Ranges.[i]
        let mutable off = 0
        while ok && off < range.Bytes.Length do
            let n = min Sftp.maxWriteChunk (range.Bytes.Length - off)
            ok <- writeRemote f (range.Offset + int64 off) range.Bytes off n
            off <- off + n
        if range.Bytes.Length > 0 then length <- range.Offset + int64 range.Bytes.Length
        i <- i + 1
    if ok && length < patch.FinalLength then
        ok <- writeRemote f (patch.FinalLength - 1L) [| 0uy |] 0 1
    ok

let private rejectedOpen (status: Sftp.StatusInfo) : VfsScope.ScopeError =
    if status.Code = Sftp.SSH_FX_NO_SUCH_FILE then VfsScope.NotFound
    elif status.Code = Sftp.SSH_FX_PERMISSION_DENIED then VfsScope.Denied
    elif status.Code = Sftp.SSH_FX_OP_UNSUPPORTED then VfsScope.Unsupported
    else
        // Includes FAILURE. The file may exist already, but v3 does not say so.
        VfsScope.BackendError

/// Whether a provider path names a direct child of the session root "/", the only
/// directory that cannot be replaced by another.
let private isRootChild (m: Mount) (segs: string[]) : bool =
    m.Lease.RootSegs.Length = 0 && segs.Length = 1

/// Create a new file in the session root and fill it. The exclusive OPEN alone
/// decides whether the name was free. Once it succeeded, every failure is Uncertain: the file exists,
/// perhaps incomplete, and is neither deleted nor retried.
let private publishNew
    (m: Mount)
    (stillLive: unit -> bool)
    (segs: string[])
    (expected: VfsScope.DocumentStamp option)
    (patch: VfsScope.DraftPatch)
    (authorize: unit -> VfsScope.ScopeResult<unit>)
    : VfsScope.ScopeResult<VfsScope.DocumentStamp> =
    if not (isRootChild m segs) then VfsScope.Err VfsScope.Unsupported
    elif expected.IsSome || not patch.IsSave || patch.BaseLength <> 0L then VfsScope.Err VfsScope.Unsupported
    elif not (isValidPatch patch) then VfsScope.Err VfsScope.InvalidRange
    else
        match fileTarget m segs with
        | VfsScope.Err e -> VfsScope.Err e
        | VfsScope.Ok target ->
            let client = m.Session.Client
            let allowed =
                match requireWritable m with
                | Error e -> Error e
                | Ok () -> checkQuotaChain client m.Lease patch.FinalLength
            match allowed with
            | Error e -> VfsScope.Err (scopeFailure m e)
            | Ok () ->
                match authorize () with
                | VfsScope.Err e -> VfsScope.Err e
                | VfsScope.Ok () when not (isLive m && stillLive ()) -> VfsScope.Err VfsScope.Revoked
                | VfsScope.Ok () ->
                    match Sftp.openExclusive client target Sftp.emptyAttrs with
                    | Sftp.ExclusiveRejected status -> VfsScope.Err (rejectedOpen status)
                    | Sftp.ExclusiveNotSent e -> VfsScope.Err (scopeFailure m e)
                    | Sftp.ExclusiveUncertain _ -> VfsScope.Err VfsScope.Uncertain
                    | Sftp.ExclusiveOpened handle ->
                        let file = remoteFile m stillLive handle
                        let written = writePatch file patch
                        let closed = closeRemote file
                        if written && closed && isLive m && stillLive () then
                            // Only an acknowledgment. The server has no revision to
                            // report, so this stamp can never be used to read or edit.
                            let stamp : VfsScope.DocumentStamp = {
                                Revision = 0L
                                Slot = 0L
                                Length = patch.FinalLength
                                Resolve = (fun () -> VfsScope.Err VfsScope.Unsupported)
                            }
                            VfsScope.Ok stamp
                        else VfsScope.Err VfsScope.Uncertain

/// Offer a mount of a server-confined session to VfsScope grants: listing, live
/// open files and bounded imports at any depth, and create-only saves directly
/// below the session root. A mount narrowed to a subdirectory offers no saves.
/// Everything issued, imports included, dies with the mount or its session. The
/// mount's quotas hold in addition to the grant's.
let documentProvider (m: Mount) : VfsScope.ScopeResult<VfsScope.Provider> =
    if not (isLive m) then VfsScope.Err VfsScope.Revoked
    elif not m.Session.ServerRooted then VfsScope.Err VfsScope.Denied
    else
        let store : VfsScope.BackingStore = {
            Stat = (fun segs -> scopeStat m segs)
            List = (fun segs -> scopeList m segs)
            ReadFile = (fun _ -> VfsScope.Err VfsScope.Unsupported)
            WriteFile = (fun _ _ -> VfsScope.Err VfsScope.Unsupported)
            Delete = (fun _ -> VfsScope.Err VfsScope.Unsupported)
            Mkdir = (fun _ -> VfsScope.Err VfsScope.Unsupported)
        }
        let capabilities (segs: string[]) : VfsScope.DocumentCapabilities =
            if not (isLive m) then VfsScope.noDocumentCapabilities
            else
                { OpenFile = true
                  ImportBlob = true
                  ReadDocument = false
                  EditDocument = false
                  CreateTarget = isRootChild m segs && not (isReadOnly m)
                  ReplaceTarget = false }
        let hooks (stillLive: unit -> bool) : VfsScope.DocumentHooks =
            { VfsScope.noDocumentHooks with
                Capabilities = capabilities
                Publish = (fun segs expected patch authorize -> publishNew m stillLive segs expected patch authorize)
                OpenLive = (fun segs -> openLive m stillLive segs)
                Import = (fun segs maxBytes -> importRemote m stillLive segs maxBytes) }
        // SFTP v3 cannot tell a directory from a later one of the same name. Only
        // the root of the session itself is known to stay the same. Always
        // installed: without an anchor, VfsScope would not pin a save's parent.
        let anchor (segs: string[]) : VfsScope.ScopeResult<unit -> bool> =
            if m.Lease.RootSegs.Length = 0 && segs.Length = 0 then VfsScope.Ok (fun () -> isLive m)
            else VfsScope.Err VfsScope.Unsupported
        let provider =
            VfsScope.createProvider store
            |> VfsScope.withLiveness (fun () -> isLive m)
            |> VfsScope.withWritePolicy (fun _ -> not (isReadOnly m))
            |> VfsScope.withFolderPolicy (fun _ -> false)
            |> VfsScope.withSessionDocumentHooks hooks
            |> VfsScope.withDirectoryAnchor anchor
        VfsScope.Ok provider

#if !HOST_TEST
// ============================================================================
// CapRpc export ("SshFs/1") for capability composition inside rbt-os.
// Zero ambient paths: callers hold only an ordinary CapRpc object reference.
// ============================================================================

let private rpcErr (msg: string) : CapRpc.Value =
    if startsWith msg "SSHFS capability revoked" then CapRpc.Error CapRpc.closed
    elif startsWith msg "SSHFS byte quota exceeded" then CapRpc.Error CapRpc.exhausted
    elif startsWith msg "SSHFS read-only" || startsWith msg "SSHFS cannot escalate" then CapRpc.Error CapRpc.denied
    elif startsWith msg "SSHFS " then CapRpc.Error CapRpc.denied
    elif isNoSuchFileErr msg then CapRpc.Error CapRpc.unknown
    else CapRpc.Error CapRpc.denied

let private freezeBytes (data: byte[]) : CapRpc.Value =
    let len = data.Length
    let h = bufAllocPrivate ((if len > 0 then len else 1) * 1<bytes>)
    if h = 0 then CapRpc.Error CapRpc.exhausted
    else
        if len > 0 then
            if bufIsContig h = 1 then
                Rt.bytesCopyIn data (bufAddrPtr h)
            else
                let mutable off = 0
                while off < len do
                    let span = min (len - off) (bufSpan h off)
                    let dst = bufAtPtr h off span
                    for j = 0 to span - 1 do
                        kWr8 dst (j * 1<bytes>) (int data.[off + j])
                    off <- off + span
        bufSetLen h len
        let grant = bufFreeze h
        if grant = noFrozenBuf then
            bufRelease h
            CapRpc.Error CapRpc.exhausted
        else
            CapRpc.Bytes grant

let private formatDirListing (entries: DirEntry[]) : byte[] =
    let mutable s = ""
    for i = 0 to entries.Length - 1 do
        let e = entries.[i]
        let kind = if e.IsDir then "d" else "f"
        s <- s + kind + "\t" + Sftp.i64ToDec e.Size + "\t" + e.Name + "\n"
    Sftp.utf8Encode s

let rec private exportMount (m: Mount) : CapRpc.Value =
    CapRpc.service "SshFs/1" [|
        CapRpc.methodOf 2 "stat" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text path ->
                match stat m path with
                | Ok s ->
                    let tag = if s.IsDir then 2L <<< 48 else 1L <<< 48
                    CapRpc.Word (tag ||| (s.Size &&& 0x0000FFFFFFFFFFFFL))
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 3 "list" CapRpc.textKind CapRpc.bytesKind (fun arg ->
            match arg with
            | CapRpc.Text path ->
                match listDir m path with
                | Ok entries -> freezeBytes (formatDirListing entries)
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 4 "read" CapRpc.textKind CapRpc.bytesKind (fun arg ->
            match arg with
            | CapRpc.Text path ->
                match readFile m path with
                | Ok data -> freezeBytes data
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 5 "openWrite" CapRpc.textKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Text path ->
                match requireWritable m with
                | Error e -> rpcErr e
                | Ok () ->
                    match validateRelPath false path with
                    | Error e -> rpcErr e
                    | Ok _ ->
                        CapRpc.service "SshFsWriter/1" [|
                            CapRpc.methodOf 2 "write" CapRpc.bytesKind CapRpc.emptyKind (fun payload ->
                                match payload with
                                | CapRpc.Bytes b ->
                                    let len = bufFrozenLength b
                                    if len < 0 then CapRpc.Error CapRpc.badType
                                    else
                                        match bufFrozenBytes b len with
                                        | None -> CapRpc.Error CapRpc.badType
                                        | Some data ->
                                            match writeFile m path data with
                                            | Ok () -> CapRpc.Empty
                                            | Error e -> rpcErr e
                                | _ -> CapRpc.Error CapRpc.badType)
                        |]
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "mkdir" CapRpc.textKind CapRpc.emptyKind (fun arg ->
            match arg with
            | CapRpc.Text path ->
                match mkdir m path with
                | Ok () -> CapRpc.Empty
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 7 "remove" CapRpc.textKind CapRpc.emptyKind (fun arg ->
            match arg with
            | CapRpc.Text path ->
                match remove m path with
                | Ok () -> CapRpc.Empty
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 8 "readOnly" CapRpc.emptyKind CapRpc.objectKind (fun _ ->
            match attenuateReadOnly m with
            | Ok ro -> exportMount ro
            | Error e -> rpcErr e)
        CapRpc.methodOf 9 "subdir" CapRpc.textKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Text subPath ->
                match attenuateSubdir subPath m with
                | Ok sub -> exportMount sub
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 10 "revoke" CapRpc.emptyKind CapRpc.emptyKind (fun _ ->
            revoke m
            CapRpc.Empty)
    |]

/// Export a mount of a server-confined session. Views derived over CapRpc share
/// that session, so they need no further check.
let capRpcService (m: Mount) : CapRpc.Value =
    if m.Session.ServerRooted then exportMount m else CapRpc.Error CapRpc.denied
#endif

// ============================================================================
// Pure-F# in-memory loopback SFTP v3 server (zero globals, zero System.IO)
// Used by bootProbe () for offline KVM verification and by host tests.
// ============================================================================

type private MemNode = {
    mutable Name: string
    IsDir: bool
    mutable Data: byte[]
    mutable Children: MemNode[]
    mutable Mtime: uint32
}

type private OpenHandle = {
    Id: uint32
    IsDirHandle: bool
    Node: MemNode // the opened object itself; survives rename and unlink
    mutable DirReadDone: bool
}

let private parseAbsPath (p: string) : string[] =
    let n = p.Length
    let buf = Array.zeroCreate<string> 64
    let mutable count = 0
    let mutable pos = 0
    while pos < n do
        while pos < n && int p.[pos] = 47 do pos <- pos + 1
        if pos < n then
            let start = pos
            while pos < n && int p.[pos] <> 47 do pos <- pos + 1
            let seg = p.Substring(start, pos - start)
            if seg = ".." then
                if count > 0 then count <- count - 1
            elif seg = "." then ()
            elif count < 64 then
                buf.[count] <- seg
                count <- count + 1
    let out = Array.zeroCreate<string> count
    for i = 0 to count - 1 do out.[i] <- buf.[i]
    out

let private nodeAttrs (node: MemNode) : Sftp.FileAttrs =
    if node.IsDir then
        {
            Flags = Sftp.SSH_FILEXFER_ATTR_PERMISSIONS ||| Sftp.SSH_FILEXFER_ATTR_ACMODTIME
            Size = 0UL
            Uid = 1000u
            Gid = 1000u
            Permissions = Sftp.S_IFDIR ||| 0x1EDu // 0755
            Atime = node.Mtime
            Mtime = node.Mtime
        }
    else
        {
            Flags = Sftp.SSH_FILEXFER_ATTR_SIZE ||| Sftp.SSH_FILEXFER_ATTR_PERMISSIONS ||| Sftp.SSH_FILEXFER_ATTR_ACMODTIME
            Size = uint64 node.Data.Length
            Uid = 1000u
            Gid = 1000u
            Permissions = Sftp.S_IFREG ||| 0x1A4u // 0644
            Atime = node.Mtime
            Mtime = node.Mtime
        }

let private findChild (dir: MemNode) (name: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < dir.Children.Length do
        if dir.Children.[i].Name = name then found <- i
        i <- i + 1
    found

let private addChild (dir: MemNode) (child: MemNode) : unit =
    let next = Array.zeroCreate<MemNode> (dir.Children.Length + 1)
    for i = 0 to dir.Children.Length - 1 do next.[i] <- dir.Children.[i]
    next.[dir.Children.Length] <- child
    dir.Children <- next

let private removeChildAt (dir: MemNode) (idx: int) : unit =
    let next = Array.zeroCreate<MemNode> (dir.Children.Length - 1)
    let mutable dst = 0
    for i = 0 to dir.Children.Length - 1 do
        if i <> idx then
            next.[dst] <- dir.Children.[i]
            dst <- dst + 1
    dir.Children <- next

let private resolveNode (root: MemNode) (segs: string[]) : MemNode option =
    let mutable cur = Some root
    let mutable i = 0
    while i < segs.Length && cur <> None do
        match cur with
        | Some node when node.IsDir ->
            let idx = findChild node segs.[i]
            cur <- if idx >= 0 then Some node.Children.[idx] else None
        | _ -> cur <- None
        i <- i + 1
    cur

let private resolveParent (root: MemNode) (segs: string[]) : (MemNode * string) option =
    if segs.Length = 0 then None
    else
        let parentSegs = Array.zeroCreate<string> (segs.Length - 1)
        for i = 0 to parentSegs.Length - 1 do parentSegs.[i] <- segs.[i]
        match resolveNode root parentSegs with
        | Some p when p.IsDir -> Some (p, segs.[segs.Length - 1])
        | _ -> None

let private statusReply (reqId: uint32) (code: uint32) (msg: string) : Sftp.Packet =
    Sftp.Status (reqId, { Code = code; Message = msg; Language = "" })

let private encodeHandle (id: uint32) : byte[] =
    let h = Array.zeroCreate<byte> 4
    Sftp.writeU32 h 0 id
    h

let private decodeHandle (h: byte[]) : uint32 option =
    if h.Length <> 4 then None else Some (Sftp.readU32 h 0)

/// Create an in-memory loopback SFTP v3 server exposed as an Sftp.SftpStream.
/// Seeded with `/work` and `/secret.txt` (outside `/work`) for isolation tests.
let createLoopbackStream () : Sftp.SftpStream =
    let workDir = { Name = "work"; IsDir = true; Data = [||]; Children = [||]; Mtime = 1700000000u }
    let secretFile = { Name = "secret.txt"; IsDir = false; Data = Sftp.utf8Encode "TOP-SECRET"; Children = [||]; Mtime = 1700000000u }
    let rootNode = { Name = ""; IsDir = true; Data = [||]; Children = [| workDir; secretFile |]; Mtime = 1700000000u }

    let mutable nextHandle = 1u
    let mutable handles : OpenHandle[] = [||]
    let mutable clock = 1700000001u
    let mutable closed = false

    // Outbound byte buffer from server to client (full wire-framed SFTP packets).
    let mutable respBuf : byte[] = [||]
    let mutable respPos = 0

    // Inbound byte accumulator from client to server.
    let mutable reqBuf : byte[] = [||]

    let enqueueReply (pkt: Sftp.Packet) =
        match Sftp.encodePacket pkt with
        | Error _ -> ()
        | Ok payload ->
            let frameLen = 4 + payload.Length
            let remaining = respBuf.Length - respPos
            let next = Array.zeroCreate<byte> (remaining + frameLen)
            if remaining > 0 then copySlice respBuf respPos next 0 remaining
            Sftp.writeU32 next remaining (uint32 payload.Length)
            copySlice payload 0 next (remaining + 4) payload.Length
            respBuf <- next
            respPos <- 0

    let addHandle (isDirH: bool) (node: MemNode) : uint32 =
        let id = nextHandle
        nextHandle <- nextHandle + 1u
        let h = { Id = id; IsDirHandle = isDirH; Node = node; DirReadDone = false }
        let next = Array.zeroCreate<OpenHandle> (handles.Length + 1)
        for i = 0 to handles.Length - 1 do next.[i] <- handles.[i]
        next.[handles.Length] <- h
        handles <- next
        id

    let findHandle (id: uint32) : int =
        let mutable found = -1
        let mutable i = 0
        while found < 0 && i < handles.Length do
            if handles.[i].Id = id then found <- i
            i <- i + 1
        found

    let dropHandle (idx: int) =
        let next = Array.zeroCreate<OpenHandle> (handles.Length - 1)
        let mutable dst = 0
        for i = 0 to handles.Length - 1 do
            if i <> idx then
                next.[dst] <- handles.[i]
                dst <- dst + 1
        handles <- next

    let handlePacket (pkt: Sftp.Packet) =
        match pkt with
        | Sftp.Init _ ->
            enqueueReply (Sftp.Version Sftp.sftpVersion)
        | Sftp.Stat (id, path) | Sftp.Lstat (id, path) ->
            match resolveNode rootNode (parseAbsPath path) with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such file")
            | Some n -> enqueueReply (Sftp.Attrs (id, nodeAttrs n))
        | Sftp.Fstat (id, hbytes) ->
            match decodeHandle hbytes with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "bad handle")
            | Some hid ->
                let idx = findHandle hid
                if idx < 0 then enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "unknown handle")
                else enqueueReply (Sftp.Attrs (id, nodeAttrs handles.[idx].Node))
        | Sftp.OpenDir (id, path) ->
            match resolveNode rootNode (parseAbsPath path) with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such directory")
            | Some n when not n.IsDir -> enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "not a directory")
            | Some n ->
                let h = addHandle true n
                enqueueReply (Sftp.Handle (id, encodeHandle h))
        | Sftp.ReadDir (id, hbytes) ->
            match decodeHandle hbytes with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "bad handle")
            | Some hid ->
                let idx = findHandle hid
                if idx < 0 || not handles.[idx].IsDirHandle then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "invalid dir handle")
                elif handles.[idx].DirReadDone then
                    enqueueReply (statusReply id Sftp.SSH_FX_EOF "eof")
                else
                    let dir = handles.[idx].Node
                    handles.[idx].DirReadDone <- true
                    let entries = Array.zeroCreate<Sftp.NameEntry> (dir.Children.Length + 2)
                    entries.[0] <- { Filename = "."; Longname = "."; Attrs = nodeAttrs dir }
                    entries.[1] <- { Filename = ".."; Longname = ".."; Attrs = nodeAttrs dir }
                    for i = 0 to dir.Children.Length - 1 do
                        let c = dir.Children.[i]
                        entries.[i + 2] <- { Filename = c.Name; Longname = c.Name; Attrs = nodeAttrs c }
                    enqueueReply (Sftp.Name (id, entries))
        | Sftp.Open (id, path, pflags, _) ->
            let segs = parseAbsPath path
            match resolveParent rootNode segs with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "missing parent")
            | Some (parent, name) ->
                let cidx = findChild parent name
                let canCreate = (pflags &&& Sftp.SSH_FXF_CREAT) <> 0u
                let trunc = (pflags &&& Sftp.SSH_FXF_TRUNC) <> 0u
                let excl = (pflags &&& Sftp.SSH_FXF_EXCL) <> 0u
                if cidx < 0 then
                    if canCreate then
                        let node = { Name = name; IsDir = false; Data = [||]; Children = [||]; Mtime = clock }
                        clock <- clock + 1u
                        addChild parent node
                        enqueueReply (Sftp.Handle (id, encodeHandle (addHandle false node)))
                    else
                        enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such file")
                elif parent.Children.[cidx].IsDir then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "is a directory")
                elif canCreate && excl then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "already exists")
                else
                    let node = parent.Children.[cidx]
                    if trunc then
                        node.Data <- [||]
                        node.Mtime <- clock
                        clock <- clock + 1u
                    enqueueReply (Sftp.Handle (id, encodeHandle (addHandle false node)))
        | Sftp.Read (id, hbytes, offset, len) ->
            match decodeHandle hbytes with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "bad handle")
            | Some hid ->
                let idx = findHandle hid
                if idx < 0 || handles.[idx].IsDirHandle then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "invalid file handle")
                else
                    let node = handles.[idx].Node
                    if offset >= uint64 node.Data.Length then
                        enqueueReply (statusReply id Sftp.SSH_FX_EOF "eof")
                    else
                        let off = int offset
                        let avail = node.Data.Length - off
                        let want = if uint64 len < uint64 avail then int len else avail
                        let out = Array.zeroCreate<byte> want
                        copySlice node.Data off out 0 want
                        enqueueReply (Sftp.Data (id, out))
        | Sftp.Write (id, hbytes, offset, data) ->
            match decodeHandle hbytes with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "bad handle")
            | Some hid ->
                let idx = findHandle hid
                if idx < 0 || handles.[idx].IsDirHandle then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "invalid file handle")
                else
                    let node = handles.[idx].Node
                    if offset > uint64 Sftp.maxPacketBytes || uint64 data.Length > uint64 Sftp.maxPacketBytes then
                        enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "write too large")
                    else
                        let off = int offset
                        let need = off + data.Length
                        if need > node.Data.Length then
                            let grown = Array.zeroCreate<byte> need
                            copySlice node.Data 0 grown 0 node.Data.Length
                            node.Data <- grown
                        copySlice data 0 node.Data off data.Length
                        node.Mtime <- clock
                        clock <- clock + 1u
                        enqueueReply (statusReply id Sftp.SSH_FX_OK "ok")
        | Sftp.Close (id, hbytes) ->
            match decodeHandle hbytes with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "bad handle")
            | Some hid ->
                let idx = findHandle hid
                if idx < 0 then enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "unknown handle")
                else
                    dropHandle idx
                    enqueueReply (statusReply id Sftp.SSH_FX_OK "ok")
        | Sftp.Mkdir (id, path, _) ->
            let segs = parseAbsPath path
            match resolveParent rootNode segs with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "missing parent")
            | Some (parent, name) ->
                if findChild parent name >= 0 then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "already exists")
                else
                    let node = { Name = name; IsDir = true; Data = [||]; Children = [||]; Mtime = clock }
                    clock <- clock + 1u
                    addChild parent node
                    enqueueReply (statusReply id Sftp.SSH_FX_OK "ok")
        | Sftp.Remove (id, path) ->
            let segs = parseAbsPath path
            match resolveParent rootNode segs with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such file")
            | Some (parent, name) ->
                let idx = findChild parent name
                if idx < 0 then enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such file")
                elif parent.Children.[idx].IsDir then enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "is a directory")
                else
                    removeChildAt parent idx
                    enqueueReply (statusReply id Sftp.SSH_FX_OK "ok")
        | Sftp.Rmdir (id, path) ->
            let segs = parseAbsPath path
            match resolveParent rootNode segs with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such dir")
            | Some (parent, name) ->
                let idx = findChild parent name
                if idx < 0 then enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such dir")
                elif not parent.Children.[idx].IsDir then enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "not a dir")
                elif parent.Children.[idx].Children.Length > 0 then enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "not empty")
                else
                    removeChildAt parent idx
                    enqueueReply (statusReply id Sftp.SSH_FX_OK "ok")
        | Sftp.Rename (id, oldPath, newPath) ->
            let oldSegs = parseAbsPath oldPath
            let newSegs = parseAbsPath newPath
            match resolveParent rootNode oldSegs, resolveParent rootNode newSegs with
            | Some (oldParent, oldName), Some (newParent, newName) ->
                let oldIdx = findChild oldParent oldName
                if oldIdx < 0 then
                    enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "source missing")
                elif findChild newParent newName >= 0 then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "destination exists")
                else
                    let node = oldParent.Children.[oldIdx]
                    removeChildAt oldParent oldIdx
                    node.Name <- newName
                    node.Mtime <- clock
                    addChild newParent node
                    clock <- clock + 1u
                    enqueueReply (statusReply id Sftp.SSH_FX_OK "ok")
            | _ -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "missing parent")
        | _ -> ()

    let processIncoming () =
        let mutable pos = 0
        let mutable keepGoing = true
        while keepGoing && reqBuf.Length - pos >= 4 do
            let len = Sftp.readU32 reqBuf pos
            if len < 1u || len > uint32 Sftp.maxPacketBytes then
                closed <- true
                keepGoing <- false
            elif reqBuf.Length - pos - 4 < int len then
                keepGoing <- false
            else
                let payload = Array.zeroCreate<byte> (int len)
                copySlice reqBuf (pos + 4) payload 0 (int len)
                pos <- pos + 4 + int len
                match Sftp.decodePacket payload with
                | Ok pkt -> handlePacket pkt
                | Error _ -> ()
        if pos > 0 then
            let rem = reqBuf.Length - pos
            let next = Array.zeroCreate<byte> rem
            if rem > 0 then copySlice reqBuf pos next 0 rem
            reqBuf <- next

    {
        Send = fun buf off len ->
            if closed || off < 0 || len < 0 || off > buf.Length - len then false
            else
                let next = Array.zeroCreate<byte> (reqBuf.Length + len)
                if reqBuf.Length > 0 then copySlice reqBuf 0 next 0 reqBuf.Length
                copySlice buf off next reqBuf.Length len
                reqBuf <- next
                processIncoming ()
                not closed
        Recv = fun buf off len ->
            if closed then 0
            elif off < 0 || len < 0 || off > buf.Length - len then -1
            else
                let avail = respBuf.Length - respPos
                if avail <= 0 then 0
                else
                    let n = if len < avail then len else avail
                    copySlice respBuf respPos buf off n
                    respPos <- respPos + n
                    if respPos = respBuf.Length then
                        respBuf <- [||]
                        respPos <- 0
                    n
        Close = fun () -> closed <- true
    }

let private probeText (expected: string) (res: VfsScope.ScopeResult<byte[]>) : bool =
    match res with
    | VfsScope.Ok data -> Sftp.utf8Decode data = expected
    | VfsScope.Err _ -> false

let private probeLiveRead (grant: VfsScope.Grant) : bool =
    match VfsScope.openFile grant 1L "note.txt" with
    | VfsScope.Err _ -> false
    | VfsScope.Ok file ->
        let window = VfsScope.readOpenFile file 6L 4
        VfsScope.closeOpenFile file
        probeText "docu" window

let private probeImport (grant: VfsScope.Grant) : bool =
    match VfsScope.importBlob grant 1L "note.txt" 64 with
    | VfsScope.Err _ -> false
    | VfsScope.Ok blob ->
        let data = VfsScope.readBlob blob 0L 64
        VfsScope.closeBlob blob
        probeText "hello-documents" data

let private probeSave (grant: VfsScope.Grant) : bool =
    match VfsScope.openSaveTarget grant 1L "saved.txt" VfsScope.CreateOnly with
    | VfsScope.Err _ -> false
    | VfsScope.Ok target ->
        let saved =
            match VfsScope.beginSave target with
            | VfsScope.Err _ -> false
            | VfsScope.Ok draft ->
                match VfsScope.writeDraft draft 0L (Sftp.utf8Encode "exported") with
                | VfsScope.Err _ ->
                    VfsScope.abortDraft draft
                    false
                | VfsScope.Ok () ->
                    match VfsScope.commitDraft draft with
                    | VfsScope.Ok () -> true
                    | VfsScope.Err _ -> false
        VfsScope.closeSaveTarget target
        saved

/// A subdirectory cannot be pinned, so no save may even start there.
let private probeNoSave (grant: VfsScope.Grant) : bool =
    match VfsScope.openSaveTarget grant 1L "saved.txt" VfsScope.CreateOnly with
    | VfsScope.Err VfsScope.Unsupported -> true
    | VfsScope.Err _ -> false
    | VfsScope.Ok target ->
        VfsScope.closeSaveTarget target
        false

let private probeGrant (m: Mount) : Result<VfsScope.Grant, string> =
    match documentProvider m with
    | VfsScope.Err _ -> Error "document provider"
    | VfsScope.Ok provider ->
        match VfsScope.issueRootGrant provider 1L "" VfsScope.ReadWrite 4096L 16 with
        | VfsScope.Err _ -> Error "document grant"
        | VfsScope.Ok grant -> Ok grant

/// Open and import below /work.
let private probeWork (work: Mount) : Result<int, string> =
    match writeFile work "note.txt" (Sftp.utf8Encode "hello-documents") with
    | Error e -> Error ("write note.txt: " + e)
    | Ok () ->
        match probeGrant work with
        | Error e -> Error ("work " + e)
        | Ok grant ->
            if not (probeLiveRead grant) then Error "live range read"
            elif not (probeImport grant) then Error "import"
            elif not (probeNoSave grant) then Error "save offered below a subdirectory"
            else Ok 3

/// Save directly below the session root, and read the file back as its owner.
let private probeRoot (root: Mount) : Result<int, string> =
    match probeGrant root with
    | Error e -> Error ("root " + e)
    | Ok grant ->
        if not (probeSave grant) then Error "create-only save"
        elif probeSave grant then Error "save replaced an existing file"
        else
            match readFile root "saved.txt" with
            | Ok data when Sftp.utf8Decode data = "exported" -> Ok 3
            | _ -> Error "saved file readback"

/// Documents through VfsScope, over a loopback session of their own. Returns the
/// number of checks passed.
let private documentProbe () : Result<int, string> =
    match Sftp.init (createLoopbackStream ()) with
    | Error e -> Error ("init: " + e)
    | Ok client ->
        let result =
            match mountServerRooted 65536L false client with
            | Error e -> Error ("mountServerRooted: " + e)
            | Ok root ->
                match attenuateSubdir "work" root with
                | Error e -> Error ("attenuateSubdir work: " + e)
                | Ok work ->
                    match probeWork work with
                    | Error e -> Error e
                    | Ok workChecks ->
                        match probeRoot root with
                        | Error e -> Error e
                        | Ok rootChecks -> Ok (workChecks + rootChecks)
        Sftp.closeClient client
        result

/// Deterministic offline boot probe exercising real SFTP v3 framing over
/// an in-memory loopback stream plus capability attenuation, quotas, escape
/// rejection, revocation cascade, and scoped document access.
let bootProbe () : Result<string, string> =
    let stream = createLoopbackStream ()
    let check cond msg = if cond then Ok () else Error ("SSHFS bootProbe failed: " + msg)
    let isErr r = match r with Error _ -> true | Ok _ -> false
    let res =
        match Sftp.init stream with
        | Error e -> Error ("init: " + e)
        | Ok client ->
            match mount "/work" 128L false client with
            | Error e -> Error ("mount: " + e)
            | Ok root ->
                let mutable checks = 0
                let step cond msg =
                    match check cond msg with
                    | Error e -> Error e
                    | Ok () -> checks <- checks + 1; Ok ()
                let mutable err : string option = None
                let run c msg = if err = None then match step c msg with Error e -> err <- Some e | Ok () -> ()
                let payload = Sftp.utf8Encode "hello-sftp"
                run (match mkdir root "sub" with Ok () -> true | Error _ -> false) "mkdir sub"
                run (match writeFile root "sub/a.txt" payload with Ok () -> true | Error _ -> false) "write sub/a.txt"
                run (match readFile root "sub/a.txt" with Ok b -> Sftp.utf8Decode b = "hello-sftp" | Error _ -> false) "read sub/a.txt"
                run (match stat root "sub/a.txt" with Ok s -> (not s.IsDir) && s.Size = 10L | Error _ -> false) "stat sub/a.txt"
                run (match listDir root "" with Ok es -> es.Length = 1 && es.[0].Name = "sub" && es.[0].IsDir | Error _ -> false) "listDir root"
                run (isErr (readFile root "../secret.txt")) "reject .. escape"
                run (isErr (readFile root "/secret.txt")) "reject abs escape"
                run (isErr (readFile root "sub\\a.txt")) "reject backslash"
                run (isErr (readFile root "sub/a\000.txt")) "reject NUL"
                let ro = attenuateReadOnly root
                match ro with
                | Error e -> err <- Some ("attenuateReadOnly: " + e)
                | Ok roMount ->
                    run (match readFile roMount "sub/a.txt" with Ok b -> Sftp.utf8Decode b = "hello-sftp" | Error _ -> false) "ro read"
                    run (isErr (writeFile roMount "sub/b.txt" payload)) "ro deny write"
                match attenuateSubdir "sub" root with
                | Error e -> err <- Some ("attenuateSubdir: " + e)
                | Ok sub ->
                    run (match readFile sub "a.txt" with Ok b -> Sftp.utf8Decode b = "hello-sftp" | Error _ -> false) "subdir read"
                    run (isErr (readFile sub "../secret.txt")) "subdir reject .."
                    run (isErr (writeFile sub "big.bin" (Array.zeroCreate<byte> 129))) "quota reject"
                    run (match rename sub "a.txt" "b.txt" with Ok () -> true | Error _ -> false) "subdir rename"
                    run (match remove sub "b.txt" with Ok () -> true | Error _ -> false) "subdir remove"
                    revoke root
                    run (not (isLive root)) "root revoked"
                    run (not (isLive sub)) "subdir cascade revoked"
                    run (isErr (listDir sub "")) "revoked subdir list denied"
                Sftp.closeClient client
                match err with
                | Some e -> Error e
                | None ->
                    match documentProbe () with
                    | Error e -> Error ("SSHFS bootProbe failed: " + e)
                    | Ok extra -> Ok ("SSHFS boot probe PASS (" + Sftp.i64ToDec (int64 (checks + extra)) + " checks)")
    res

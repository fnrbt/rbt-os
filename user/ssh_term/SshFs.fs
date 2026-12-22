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

let private isSafeChar (c: int) : bool =
    c >= 32 && c < 127 && c <> 92 // printable ASCII excluding '\\'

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
            match Sftp.listDir client (joinPosix dirSegs) with
            | Error e -> err <- Some e
            | Ok rawEntries ->
                let mutable i = 0
                while err = None && i < rawEntries.Length do
                    let e = rawEntries.[i]
                    if e.Filename <> "." && e.Filename <> ".." then
                        if Sftp.isDir e.Attrs then
                            if sp >= stack.Length then
                                let grown = Array.zeroCreate<string[]> (stack.Length * 2)
                                for j = 0 to stack.Length - 1 do grown.[j] <- stack.[j]
                                stack <- grown
                            stack.[sp] <- concatSegs dirSegs [| e.Filename |]
                            sp <- sp + 1
                        elif not (Sftp.isSymlink e.Attrs) then
                            let sz =
                                if Sftp.hasSize e.Attrs && e.Attrs.Size <= uint64 0x7FFFFFFFFFFFFFFFL then
                                    int64 e.Attrs.Size
                                else 0L
                            if sz > 0x7FFFFFFFFFFFFFFFL - used then
                                err <- Some "SSHFS subtree size overflow"
                            else
                                used <- used + sz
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

/// Mount a remote directory over an initialized SFTP v3 client as a rooted capability.
let mount (rootPath: string) (maxBytes: int64) (readOnly: bool) (client: Sftp.Client) : Result<Mount, string> =
    if maxBytes < 0L then Error "SSHFS maxBytes must be non-negative"
    elif client.Closed then Error "SSHFS SFTP client is closed"
    else
        match canonicalizeRoot rootPath with
        | Error e -> Error e
        | Ok rootSegs ->
            match verifyRemoteDir client rootSegs with
            | Error e -> Error e
            | Ok () ->
                let session = { Client = client; NextGen = 1L; Closed = false }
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
            match verifyRemoteDir m.Session.Client childSegs with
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
            let target = joinPosix (concatSegs m.Lease.RootSegs relSegs)
            match Sftp.listDir m.Session.Client target with
            | Error e -> Error e
            | Ok raw ->
                let tmp = Array.zeroCreate<DirEntry> raw.Length
                let mutable count = 0
                for i = 0 to raw.Length - 1 do
                    let e = raw.[i]
                    if e.Filename <> "." && e.Filename <> ".." then
                        tmp.[count] <- {
                            Name = e.Filename
                            IsDir = Sftp.isDir e.Attrs
                            Size = if Sftp.hasSize e.Attrs && e.Attrs.Size <= uint64 0x7FFFFFFFFFFFFFFFL then int64 e.Attrs.Size else 0L
                            Permissions = e.Attrs.Permissions
                            Mtime = e.Attrs.Mtime
                        }
                        count <- count + 1
                let out = Array.zeroCreate<DirEntry> count
                for i = 0 to count - 1 do out.[i] <- tmp.[i]
                sortEntries out
                Ok out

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

let rec capRpcService (m: Mount) : CapRpc.Value =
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
            | Ok ro -> capRpcService ro
            | Error e -> rpcErr e)
        CapRpc.methodOf 9 "subdir" CapRpc.textKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Text subPath ->
                match attenuateSubdir subPath m with
                | Ok sub -> capRpcService sub
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 10 "revoke" CapRpc.emptyKind CapRpc.emptyKind (fun _ ->
            revoke m
            CapRpc.Empty)
    |]
#endif

// ============================================================================
// Pure-F# in-memory loopback SFTP v3 server (zero globals, zero System.IO)
// Used by bootProbe () for offline KVM verification and by host tests.
// ============================================================================

type private MemNode = {
    Name: string
    IsDir: bool
    mutable Data: byte[]
    mutable Children: MemNode[]
    mutable Mtime: uint32
}

type private OpenHandle = {
    Id: uint32
    IsDirHandle: bool
    PathSegs: string[]
    mutable DirReadDone: bool
}

let private copySlice (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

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

    let addHandle (isDirH: bool) (segs: string[]) : uint32 =
        let id = nextHandle
        nextHandle <- nextHandle + 1u
        let h = { Id = id; IsDirHandle = isDirH; PathSegs = segs; DirReadDone = false }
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
        | Sftp.OpenDir (id, path) ->
            let segs = parseAbsPath path
            match resolveNode rootNode segs with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such directory")
            | Some n when not n.IsDir -> enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "not a directory")
            | Some _ ->
                let h = addHandle true segs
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
                    match resolveNode rootNode handles.[idx].PathSegs with
                    | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "gone")
                    | Some dir ->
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
                        enqueueReply (Sftp.Handle (id, encodeHandle (addHandle false segs)))
                    else
                        enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "no such file")
                elif parent.Children.[cidx].IsDir then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "is a directory")
                elif canCreate && excl then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "already exists")
                else
                    if trunc then
                        parent.Children.[cidx].Data <- [||]
                        parent.Children.[cidx].Mtime <- clock
                        clock <- clock + 1u
                    enqueueReply (Sftp.Handle (id, encodeHandle (addHandle false segs)))
        | Sftp.Read (id, hbytes, offset, len) ->
            match decodeHandle hbytes with
            | None -> enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "bad handle")
            | Some hid ->
                let idx = findHandle hid
                if idx < 0 || handles.[idx].IsDirHandle then
                    enqueueReply (statusReply id Sftp.SSH_FX_FAILURE "invalid file handle")
                else
                    match resolveNode rootNode handles.[idx].PathSegs with
                    | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "gone")
                    | Some node ->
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
                    match resolveNode rootNode handles.[idx].PathSegs with
                    | None -> enqueueReply (statusReply id Sftp.SSH_FX_NO_SUCH_FILE "gone")
                    | Some node ->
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
                    addChild newParent { node with Name = newName; Mtime = clock }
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

/// Deterministic offline boot probe exercising real SFTP v3 framing over
/// an in-memory loopback stream plus capability attenuation, quotas, escape
/// rejection, and revocation cascade.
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
                | None -> Ok ("SSHFS boot probe PASS (" + Sftp.i64ToDec (int64 checks) + " checks)")
    res

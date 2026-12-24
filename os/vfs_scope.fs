module VfsScope

// ============================================================================
// Per-process capability-scoped directory/file service.
//
// No ambient authority and no global registry: every operation requires an
// explicit Grant bound to a live Provider instance, an explicit holder token,
// a monotonic generation token, a canonical subtree root, explicit rights
// (ReadOnly | ReadWrite), and explicit byte + entry-count quotas.
//
// Authorization, path containment, rights, and quota accounting are all
// enforced at the Provider boundary from the server-side Lease (never by
// trusting caller-supplied fields). Revoking a Lease bumps its generation
// token and immediately invalidates the grant and any narrowed descendants
// without disturbing sibling or parent grants.
//
// Layers cleanly over transactional JFS via jfsStore (non-host builds), or
// any BackingStore adapter matching the same atomic whole-file semantics.
// ============================================================================

type Rights =
    | ReadOnly
    | ReadWrite

type EntryKind =
    | File
    | Dir

[<Struct>]
type Stat = { Kind: EntryKind; Size: int64 }

type DirEntry = { Name: string; Kind: EntryKind; Size: int64 }

type ScopeError =
    | Revoked
    | InvalidPath
    | Denied
    | QuotaExceeded
    | EntryLimitExceeded
    | NotFound
    | AlreadyExists
    | IsDirectory
    | NotDirectory
    | NotEmpty
    | BackendError

type ScopeResult<'T> =
    | Ok of 'T
    | Err of ScopeError

/// Pluggable backing store adapter matching transactional JFS semantics.
/// Paths are validated, normalized arrays of single-component names
/// relative to the backing store root (empty array = volume root).
type BackingStore = {
    Stat: string[] -> ScopeResult<Stat>
    List: string[] -> ScopeResult<DirEntry[]>
    ReadFile: string[] -> ScopeResult<byte[]>
    /// Atomically create or replace a regular file with the exact byte
    /// contents (grow, shrink, or 0-byte). On failure, leave prior state intact.
    WriteFile: string[] -> byte[] -> ScopeResult<unit>
    Delete: string[] -> ScopeResult<unit>
    Mkdir: string[] -> ScopeResult<unit>
}

// Private server-side lease record. Every authorization, quota, and scoping
// decision reads from the Lease chain, never from copied client fields.
type private Lease = {
    mutable Generation: int64
    Holder: int64
    Root: string[]
    Rights: Rights
    ByteQuota: int64
    EntryQuota: int
    mutable Active: bool
    Parent: Lease option
}

type Provider = private {
    Store: BackingStore
    HasRename: bool
    RenameFn: string[] -> string[] -> ScopeResult<unit>
    HasTruncate: bool
    TruncateFn: string[] -> int64 -> ScopeResult<unit>
    HasReadRange: bool
    ReadRangeFn: string[] -> int64 -> int -> ScopeResult<byte[]>
    mutable NextGen: int64
    mutable Retired: bool
}

type Grant = private {
    Scope: Provider
    Lease: Lease
    Generation: int64
    Holder: int64
}

[<Literal>]
let maxSegmentLen = 56

[<Literal>]
let maxPathDepth = 32

let private nextGeneration (provider: Provider) =
    let g = provider.NextGen
    provider.NextGen <- g + 1L
    g

let private concatSegments (prefix: string[]) (rel: string[]) : string[] =
    if prefix.Length = 0 then rel
    elif rel.Length = 0 then prefix
    else
        let out = Array.zeroCreate<string> (prefix.Length + rel.Length)
        for i = 0 to prefix.Length - 1 do out.[i] <- prefix.[i]
        for i = 0 to rel.Length - 1 do out.[prefix.Length + i] <- rel.[i]
        out

/// Strictly validate and normalize a relative path within a granted subtree.
/// Rejects:
///   - empty path when allowRoot = false
///   - leading '/' (absolute escape)
///   - trailing '/' or consecutive '//' (empty segments)
///   - '..' traversal segments
///   - '\\' backslash tricks
///   - NUL (0x00) and non-printable ASCII control chars (< 0x20 or >= 0x7F)
///   - segments longer than 56 bytes (JFS dirent limit) or depth > 32
/// Normalizes '.' segments strictly within the granted subtree.
let validatePath (allowRoot: bool) (path: string) : ScopeResult<string[]> =
    let n = path.Length
    if n = 0 then
        if allowRoot then Ok [||] else Err InvalidPath
    else
        let buf = Array.zeroCreate<string> maxPathDepth
        let mutable count = 0
        let mutable pos = 0
        let mutable ok = true
        // Reject leading '/' (absolute path escape).
        if int path.[0] = 47 then ok <- false
        // Reject trailing '/' (empty trailing segment).
        if ok && int path.[n - 1] = 47 then ok <- false
        while ok && pos < n do
            let start = pos
            while ok && pos < n && int path.[pos] <> 47 do
                let c = int path.[pos]
                // Printable ASCII only; reject NUL, control chars, DEL, and '\\'.
                if c < 32 || c >= 127 || c = 92 then ok <- false
                pos <- pos + 1
            if ok then
                let segLen = pos - start
                if segLen <= 0 || segLen > maxSegmentLen then
                    ok <- false
                else
                    let seg = path.Substring(start, segLen)
                    if seg = ".." then
                        ok <- false
                    elif seg = "." then
                        // Normalize strictly inside the subtree.
                        ()
                    else
                        if count >= maxPathDepth then ok <- false
                        else
                            buf.[count] <- seg
                            count <- count + 1
                if pos < n then
                    // Skip '/'; next iteration verifies non-empty segment.
                    pos <- pos + 1
                    if pos >= n || int path.[pos] = 47 then ok <- false
        if not ok then Err InvalidPath
        elif count = 0 then
            if allowRoot then Ok [||] else Err InvalidPath
        else Ok (Array.sub buf 0 count)

let private leaseChainActive (lease: Lease) =
    let mutable active = true
    let mutable cur = Some lease
    let mutable doneWalk = false
    while not doneWalk do
        match cur with
        | None -> doneWalk <- true
        | Some l ->
            if not l.Active then
                active <- false
                doneWalk <- true
            else
                cur <- l.Parent
    active

let private checkLive (grant: Grant) : bool =
    not grant.Scope.Retired &&
    grant.Lease.Active &&
    grant.Generation = grant.Lease.Generation &&
    grant.Holder = grant.Lease.Holder &&
    leaseChainActive grant.Lease

let private hasWriteRight (lease: Lease) : bool =
    let mutable writable = true
    let mutable cur = Some lease
    let mutable doneWalk = false
    while not doneWalk do
        match cur with
        | None -> doneWalk <- true
        | Some l ->
            if l.Rights <> ReadWrite then
                writable <- false
                doneWalk <- true
            else
                cur <- l.Parent
    writable

let private verifyDirExists (store: BackingStore) (root: string[]) : ScopeResult<unit> =
    match store.Stat root with
    | Ok s ->
        match s.Kind with
        | Dir -> Ok ()
        | File -> Err NotDirectory
    | Err e -> Err e

// Recursively compute authoritative byte and entry usage for a subtree.
// Entries count all files and subdirectories below root (excluding root itself).
// Uses an explicit stack (no unbounded recursion) capped by maxPathDepth.
let private measureUsage (store: BackingStore) (root: string[]) : ScopeResult<struct (int64 * int)> =
    let mutable stack = [| root |]
    let mutable sp = 1
    let mutable usedBytes = 0L
    let mutable usedEntries = 0
    let mutable failed : ScopeError option = None
    while sp > 0 && failed = None do
        sp <- sp - 1
        let dir = stack.[sp]
        match store.List dir with
        | Err e -> failed <- Some e
        | Ok entries ->
            let mutable i = 0
            while i < entries.Length && failed = None do
                let e = entries.[i]
                usedEntries <- usedEntries + 1
                match e.Kind with
                | File ->
                    if e.Size < 0L then failed <- Some BackendError
                    else usedBytes <- usedBytes + e.Size
                | Dir ->
                    let child = concatSegments dir [| e.Name |]
                    if sp >= stack.Length then
                        let grown = Array.zeroCreate<string[]> (stack.Length * 2)
                        for j = 0 to stack.Length - 1 do grown.[j] <- stack.[j]
                        stack <- grown
                    stack.[sp] <- child
                    sp <- sp + 1
                i <- i + 1
    match failed with
    | Some e -> Err e
    | None -> Ok (struct (usedBytes, usedEntries))

let private checkQuotaChain (store: BackingStore) (lease: Lease) (deltaBytes: int64) (deltaEntries: int) : ScopeResult<unit> =
    let mutable cur = Some lease
    let mutable err : ScopeError option = None
    let mutable doneWalk = false
    while not doneWalk && err = None do
        match cur with
        | None -> doneWalk <- true
        | Some l ->
            match measureUsage store l.Root with
            | Err e -> err <- Some e
            | Ok (struct (usedBytes, usedEntries)) ->
                if deltaBytes > 0L && usedBytes > l.ByteQuota - deltaBytes then
                    err <- Some QuotaExceeded
                elif deltaBytes <= 0L && usedBytes + deltaBytes > l.ByteQuota then
                    err <- Some QuotaExceeded
                elif deltaEntries > 0 && usedEntries > l.EntryQuota - deltaEntries then
                    err <- Some EntryLimitExceeded
                else
                    cur <- l.Parent
    match err with
    | Some e -> Err e
    | None -> Ok ()

/// Create an isolated scoped VFS provider over a BackingStore without optional rename/truncate/readRange hooks.
let createProvider (store: BackingStore) : Provider =
    { Store = store
      HasRename = false
      RenameFn = (fun _ _ -> Err BackendError)
      HasTruncate = false
      TruncateFn = (fun _ _ -> Err BackendError)
      HasReadRange = false
      ReadRangeFn = (fun _ _ _ -> Err BackendError)
      NextGen = 1L
      Retired = false }

/// Create an isolated scoped VFS provider over a BackingStore with an atomic rename hook.
let createProviderWithRename
    (store: BackingStore)
    (renameFn: string[] -> string[] -> ScopeResult<unit>)
    : Provider =
    { Store = store
      HasRename = true
      RenameFn = renameFn
      HasTruncate = false
      TruncateFn = (fun _ _ -> Err BackendError)
      HasReadRange = false
      ReadRangeFn = (fun _ _ _ -> Err BackendError)
      NextGen = 1L
      Retired = false }

/// Create an isolated scoped VFS provider over a BackingStore with atomic rename and truncate hooks.
let createProviderWithRenameAndTruncate
    (store: BackingStore)
    (renameFn: string[] -> string[] -> ScopeResult<unit>)
    (truncateFn: string[] -> int64 -> ScopeResult<unit>)
    : Provider =
    { Store = store
      HasRename = true
      RenameFn = renameFn
      HasTruncate = true
      TruncateFn = truncateFn
      HasReadRange = false
      ReadRangeFn = (fun _ _ _ -> Err BackendError)
      NextGen = 1L
      Retired = false }

/// Create an isolated scoped VFS provider over a BackingStore with an on-demand range-read hook.
let createProviderWithReadRange
    (store: BackingStore)
    (readRangeFn: string[] -> int64 -> int -> ScopeResult<byte[]>)
    : Provider =
    { Store = store
      HasRename = false
      RenameFn = (fun _ _ -> Err BackendError)
      HasTruncate = false
      TruncateFn = (fun _ _ -> Err BackendError)
      HasReadRange = true
      ReadRangeFn = readRangeFn
      NextGen = 1L
      Retired = false }

/// Create an isolated scoped VFS provider with rename, truncate, and on-demand range-read hooks.
let createProviderWithHooks
    (store: BackingStore)
    (renameFn: string[] -> string[] -> ScopeResult<unit>)
    (truncateFn: string[] -> int64 -> ScopeResult<unit>)
    (readRangeFn: string[] -> int64 -> int -> ScopeResult<byte[]>)
    : Provider =
    { Store = store
      HasRename = true
      RenameFn = renameFn
      HasTruncate = true
      TruncateFn = truncateFn
      HasReadRange = true
      ReadRangeFn = readRangeFn
      NextGen = 1L
      Retired = false }

/// Retire the provider, immediately invalidating all grants it issued.
let retire (provider: Provider) : unit =
    provider.Retired <- true

/// Issue a root-level scoped grant bound to an existing directory prefix,
/// explicit holder token, rights, byte quota, and entry-count quota.
let issueRootGrant
    (provider: Provider)
    (holder: int64)
    (subdir: string)
    (rights: Rights)
    (byteQuota: int64)
    (entryQuota: int)
    : ScopeResult<Grant> =
    if provider.Retired then Err Revoked
    elif byteQuota < 0L || entryQuota < 0 then Err Denied
    else
        match validatePath true subdir with
        | Err e -> Err e
        | Ok root ->
            match verifyDirExists provider.Store root with
            | Err e -> Err e
            | Ok () ->
                let gen = nextGeneration provider
                let lease = {
                    Generation = gen
                    Holder = holder
                    Root = root
                    Rights = rights
                    ByteQuota = byteQuota
                    EntryQuota = entryQuota
                    Active = true
                    Parent = None
                }
                Ok { Scope = provider; Lease = lease; Generation = gen; Holder = holder }

/// Delegate a strictly narrower child grant (deeper subdir, same or narrower
/// rights, same or smaller byte & entry quotas). Never escalates authority.
let narrow
    (parent: Grant)
    (childHolder: int64)
    (subdir: string)
    (rights: Rights)
    (byteQuota: int64)
    (entryQuota: int)
    : ScopeResult<Grant> =
    if not (checkLive parent) then Err Revoked
    elif byteQuota < 0L || byteQuota > parent.Lease.ByteQuota then Err Denied
    elif entryQuota < 0 || entryQuota > parent.Lease.EntryQuota then Err Denied
    elif parent.Lease.Rights = ReadOnly && rights = ReadWrite then Err Denied
    else
        match validatePath true subdir with
        | Err e -> Err e
        | Ok rel ->
            let childRoot = concatSegments parent.Lease.Root rel
            match verifyDirExists parent.Scope.Store childRoot with
            | Err e -> Err e
            | Ok () ->
                let gen = nextGeneration parent.Scope
                let lease = {
                    Generation = gen
                    Holder = childHolder
                    Root = childRoot
                    Rights = rights
                    ByteQuota = byteQuota
                    EntryQuota = entryQuota
                    Active = true
                    Parent = Some parent.Lease
                }
                Ok { Scope = parent.Scope; Lease = lease; Generation = gen; Holder = childHolder }

/// Revoke a grant by invalidating its generation token. Any narrowed child
/// grants derived from it are also invalidated; sibling and parent grants
/// remain unaffected.
let revoke (grant: Grant) : unit =
    grant.Lease.Active <- false
    grant.Lease.Generation <- nextGeneration grant.Scope

/// Check whether a grant is currently live (neither revoked nor retired).
let isLive (grant: Grant) : bool = checkLive grant

let grantRights (grant: Grant) : Rights = grant.Lease.Rights
let grantByteQuota (grant: Grant) : int64 = grant.Lease.ByteQuota
let grantEntryQuota (grant: Grant) : int = grant.Lease.EntryQuota
let grantHolder (grant: Grant) : int64 = grant.Holder
let grantGeneration (grant: Grant) : int64 = grant.Generation

let grantRoot (grant: Grant) : string =
    let segs = grant.Lease.Root
    if segs.Length = 0 then ""
    else
        let mutable s = segs.[0]
        for i = 1 to segs.Length - 1 do
            s <- s + "/" + segs.[i]
        s

let list (grant: Grant) (path: string) : ScopeResult<DirEntry[]> =
    if not (checkLive grant) then Err Revoked
    else
        match validatePath true path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            grant.Scope.Store.List target

let stat (grant: Grant) (path: string) : ScopeResult<Stat> =
    if not (checkLive grant) then Err Revoked
    else
        match validatePath true path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            grant.Scope.Store.Stat target

let read (grant: Grant) (path: string) : ScopeResult<byte[]> =
    if not (checkLive grant) then Err Revoked
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            grant.Scope.Store.ReadFile target

let private readRangeTarget (scope: Provider) (target: string[]) (offset: int64) (len: int) : ScopeResult<byte[]> =
    if offset < 0L || len < 0 then Err BackendError
    elif scope.HasReadRange then
        scope.ReadRangeFn target offset len
    else
        match scope.Store.ReadFile target with
        | Err e -> Err e
        | Ok data ->
            let total = int64 data.Length
            if offset > total then Err BackendError
            elif len = 0 || offset = total then Ok [||]
            else
                let remLen = total - offset
                let take = if int64 len < remLen then len else int remLen
                let out = Array.zeroCreate<byte> take
                for i = 0 to take - 1 do
                    out.[i] <- data.[int offset + i]
                Ok out

/// Read a byte window `[offset, offset + len)` from a regular file within the grant.
/// Uses the provider's on-demand range-read hook when available (never pinning the full file).
let readRange (grant: Grant) (path: string) (offset: int64) (len: int) : ScopeResult<byte[]> =
    if not (checkLive grant) then Err Revoked
    elif offset < 0L || len < 0 then Err BackendError
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            match grant.Scope.Store.Stat target with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok s ->
                if offset > s.Size then Err BackendError
                elif len = 0 || offset = s.Size then Ok [||]
                else readRangeTarget grant.Scope target offset len

#if RBT || BLOB_HOST || CAPRPC_HOST
let private mapScopeErrToBlob (e: ScopeError) : Blob.BlobError =
    match e with
    | Revoked -> Blob.Revoked
    | NotFound -> Blob.NotFound
    | Denied -> Blob.Denied
    | InvalidPath | IsDirectory | NotDirectory -> Blob.InvalidArg
    | _ -> Blob.BackendError

/// Open a regular file as a non-RAM-pinned read-only Blob/1 capability bound
/// to this grant. Revoking the grant or retiring the provider immediately
/// invalidates the returned Blob and all slices derived from it.
let openReadBlob (grant: Grant) (path: string) : ScopeResult<Blob.Blob> =
    if not (checkLive grant) then Err Revoked
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            match grant.Scope.Store.Stat target with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok s ->
                let ct = "application/octet-stream"
                let statFn () =
                    if not (checkLive grant) then Blob.Err Blob.Revoked
                    else
                        match grant.Scope.Store.Stat target with
                        | Err e -> Blob.Err (mapScopeErrToBlob e)
                        | Ok cur when cur.Kind = Dir -> Blob.Err Blob.InvalidArg
                        | Ok cur -> Blob.Ok ({ Size = cur.Size; DigestHex = ""; ContentType = ct; ReadOnly = true } : Blob.BlobStat)
                let readAt (offset: int64) (len: int) =
                    if not (checkLive grant) then Blob.Err Blob.Revoked
                    else
                        match readRangeTarget grant.Scope target offset len with
                        | Ok bytes -> Blob.Ok bytes
                        | Err e -> Blob.Err (mapScopeErrToBlob e)
                match Blob.createWithHooks s.Size ct statFn None readAt with
                | Blob.Ok b -> Ok b
                | Blob.Err _ -> Err BackendError
#endif

let write (grant: Grant) (path: string) (data: byte[]) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            let store = grant.Scope.Store
            let existing =
                match store.Stat target with
                | Ok s ->
                    match s.Kind with
                    | Dir -> Err IsDirectory
                    | File -> Ok (struct (s.Size, 0))
                | Err NotFound -> Ok (struct (0L, 1))
                | Err e -> Err e
            match existing with
            | Err e -> Err e
            | Ok (struct (oldSize, deltaEntries)) ->
                let deltaBytes = int64 data.Length - oldSize
                match checkQuotaChain store grant.Lease deltaBytes deltaEntries with
                | Err e -> Err e
                | Ok () -> store.WriteFile target data

let delete (grant: Grant) (path: string) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            grant.Scope.Store.Delete target

let mkdir (grant: Grant) (path: string) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            let store = grant.Scope.Store
            match store.Stat target with
            | Ok _ -> Err AlreadyExists
            | Err NotFound ->
                match checkQuotaChain store grant.Lease 0L 1 with
                | Err e -> Err e
                | Ok () -> store.Mkdir target
            | Err e -> Err e

/// Atomically rename a regular file within the same granted subtree.
/// Preserves file contents and total byte/entry quota accounting without
/// modifying any other entry. Returns BackendError on backing stores that
/// do not provide atomic rename (e.g., current JFS IPC protocol).
let rename (grant: Grant) (oldPath: string) (newPath: string) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    elif not grant.Scope.HasRename then Err BackendError
    else
        match validatePath false oldPath with
        | Err e -> Err e
        | Ok oldRel ->
            match validatePath false newPath with
            | Err e -> Err e
            | Ok newRel ->
                let src = concatSegments grant.Lease.Root oldRel
                let dst = concatSegments grant.Lease.Root newRel
                let store = grant.Scope.Store
                match store.Stat src with
                | Err e -> Err e
                | Ok s when s.Kind = Dir -> Err IsDirectory
                | Ok _ ->
                    match store.Stat dst with
                    | Ok _ -> Err AlreadyExists
                    | Err NotFound -> grant.Scope.RenameFn src dst
                    | Err e -> Err e

/// Resize a regular file within the granted subtree (shrink truncates to exact
/// length; extend zero-fills the new tail while enforcing byte quotas across
/// the lease chain). Returns BackendError on backing stores that do not
/// provide truncate or when newSize is negative/unsupported.
let truncate (grant: Grant) (path: string) (newSize: int64) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    elif not grant.Scope.HasTruncate then Err BackendError
    elif newSize < 0L then Err BackendError
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            let store = grant.Scope.Store
            match store.Stat target with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok s ->
                let deltaBytes = newSize - s.Size
                if deltaBytes > 0L then
                    match checkQuotaChain store grant.Lease deltaBytes 0 with
                    | Err e -> Err e
                    | Ok () -> grant.Scope.TruncateFn target newSize
                else
                    grant.Scope.TruncateFn target newSize

#if RBT || CAPRPC_HOST
[<Literal>]
let rightRead = 1L

[<Literal>]
let rightWrite = 2L

[<Literal>]
let maxRpcOpenFds = 64

[<Literal>]
let maxRpcReadBytes = 65536

[<Literal>]
let maxRpcWriteBytes = 65536

type private RpcFdEntry = {
    mutable Fd: int64
    mutable Path: string
    mutable Rights: int64
    mutable Open: bool
}

let private mapScopeErrToCapRpc (e: ScopeError) : int =
    match e with
    | Revoked | Denied | AlreadyExists -> CapRpc.denied
    | NotFound -> CapRpc.unknown
    | QuotaExceeded | EntryLimitExceeded -> CapRpc.exhausted
    | InvalidPath | IsDirectory | NotDirectory | NotEmpty -> CapRpc.badType
    | BackendError -> CapRpc.closed

#if CAPRPC_HOST && !RBT
let private vfsInt64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let mutable n = if v < 0L then -v else v
        let buf = Array.zeroCreate<byte> 24
        let mutable i = 24
        while n > 0L && i > 0 do
            i <- i - 1
            buf.[i] <- byte (48L + (n % 10L))
            n <- n / 10L
        if v < 0L && i > 0 then
            i <- i - 1
            buf.[i] <- 45uy
        let mutable s = ""
        let mutable j = i
        while j < 24 do
            s <- s + string (char (int buf.[j]))
            j <- j + 1
        s

let private vfsParseOffsetLen (s: string) : (int64 * int64) option =
    if isNull s || s.Length = 0 then None
    else
        let mutable colon = -1
        let mutable i = 0
        while i < s.Length && colon < 0 do
            if s.[i] = ':' then colon <- i
            i <- i + 1
        if colon <= 0 || colon >= s.Length - 1 then None
        else
            let parsePart startIdx endIdx =
                let mutable v = 0L
                let mutable ok = endIdx > startIdx
                let mutable k = startIdx
                while ok && k < endIdx do
                    let c = int s.[k]
                    if c < 48 || c > 57 then ok <- false
                    else
                        let d = int64 (c - 48)
                        if v > (0x7FFFFFFFFFFFFFFFL - d) / 10L then ok <- false
                        else v <- v * 10L + d
                    k <- k + 1
                if ok then Some v else None
            match parsePart 0 colon, parsePart (colon + 1) s.Length with
            | Some off, Some len -> Some (off, len)
            | _ -> None

let private mapBlobErrToCapRpc (e: Blob.BlobError) : int =
    match e with
    | Blob.Revoked | Blob.Denied -> CapRpc.denied
    | Blob.InvalidArg | Blob.OutOfRange -> CapRpc.badType
    | Blob.NotFound -> CapRpc.unknown
    | Blob.BackendError | Blob.Corrupt -> CapRpc.closed

let rec private blobToCapRpc (blob: Blob.Blob) : CapRpc.Value =
    CapRpc.service "Blob/1" [|
        CapRpc.methodOf 2 "size" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
            match Blob.size blob with
            | Blob.Ok sz -> CapRpc.Word sz
            | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e))
        CapRpc.methodOf 3 "stat" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match Blob.stat blob with
            | Blob.Ok s ->
                let ro = if s.ReadOnly then "1" else "0"
                CapRpc.Text (vfsInt64ToDec s.Size + "|" + s.DigestHex + "|" + s.ContentType + "|" + ro)
            | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e))
        CapRpc.methodOf 4 "digest" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match Blob.digest blob with
            | Blob.Ok d -> CapRpc.Text (d.Algorithm + ":" + d.Hex)
            | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e))
        CapRpc.methodOf 5 "read" CapRpc.textKind CapRpc.bytesKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match vfsParseOffsetLen spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (off, len64) ->
                    if len64 < 0L || len64 > int64 Blob.MaxRpcReadBytes then
                        CapRpc.Error CapRpc.badType
                    else
                        match Blob.read blob off (int len64) with
                        | Blob.Ok bytes ->
                            let fb = CapRpc.freezeBytes bytes
                            if fb = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                            else CapRpc.Bytes fb
                        | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "slice" CapRpc.textKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match vfsParseOffsetLen spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (off, len64) ->
                    match Blob.slice blob off len64 with
                    | Blob.Ok sub -> blobToCapRpc sub
                    | Blob.Err e -> CapRpc.Error (mapBlobErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
    |]
#else
let private blobToCapRpc (blob: Blob.Blob) : CapRpc.Value =
    Blob.capRpcService blob
#endif

/// Expose a VfsScope.Grant as a capability-scoped "Vfs/1" CapRpc service.
/// Methods:
///   2  "open"      (Tuple[Text path; Word rights] -> Word fd)
///   3  "read"      (Tuple[Word fd; Word offset; Word len] -> Bytes)
///   4  "write"     (Tuple[Word fd; Word offset; Bytes data] -> Word written)
///   5  "stat"      (Text path -> Record{ is_dir; size })
///   6  "close"     (Word fd -> Empty)
///   7  "unlink"    (Text path -> Empty)
///   8  "mkdir"     (Text path -> Empty)
///   9  "list"      (Text path -> List[Record{ name; is_dir; size }])
///   10 "revoke"    (Empty -> Empty)
///   11 "rename"    (Tuple[Text oldPath; Text newPath] -> Empty)
///   12 "truncate"  (Tuple[Word fd; Word newSize] -> Empty)
///   13 "open_blob" (Text path -> Object "Blob/1")
let capRpcService (grant: Grant) : CapRpc.Value =
    let fds = ResizeArray<RpcFdEntry>(16)
    let mutable nextFd = 1L
    let mutable localRevoked = false

    let closeAllFds () : unit =
        for i = 0 to fds.Count - 1 do
            let e = fds.[i]
            if e.Open then
                e.Open <- false
                e.Fd <- 0L
                e.Path <- ""
                e.Rights <- 0L

    let ensureLive () : bool =
        if localRevoked || not (checkLive grant) then
            closeAllFds ()
            false
        else
            true

    let findFd (fd: int64) : int =
        if fd <= 0L then -1
        else
            let mutable i = 0
            let mutable found = -1
            while i < fds.Count && found < 0 do
                let e = fds.[i]
                if e.Open && e.Fd = fd then found <- i
                i <- i + 1
            found

    let openCount () : int =
        let mutable n = 0
        let mutable i = 0
        while i < fds.Count do
            if fds.[i].Open then n <- n + 1
            i <- i + 1
        n

    let allocFd (path: string) (rights: int64) : int64 =
        if openCount () >= maxRpcOpenFds then -1L
        else
            let fd = nextFd
            if nextFd < 0x7FFFFFFFFFFFFFFEL then
                nextFd <- nextFd + 1L
            let mutable freeIdx = -1
            let mutable i = 0
            while i < fds.Count && freeIdx < 0 do
                if not fds.[i].Open then freeIdx <- i
                i <- i + 1
            let entry = { Fd = fd; Path = path; Rights = rights; Open = true }
            if freeIdx >= 0 then fds.[freeIdx] <- entry
            else fds.Add entry
            fd

    let onDrop () : unit =
        localRevoked <- true
        closeAllFds ()

    CapRpc.serviceWithDrop "Vfs/1" onDrop [|
        CapRpc.methodOf 2 "open" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 2 ->
                    match items.[0], items.[1] with
                    | CapRpc.Text path, CapRpc.Word rights ->
                        if rights <= 0L || (rights &&& (~~~(rightRead ||| rightWrite))) <> 0L then
                            CapRpc.Error CapRpc.badType
                        elif (rights &&& rightWrite) <> 0L && not (hasWriteRight grant.Lease) then
                            CapRpc.Error CapRpc.denied
                        else
                            match validatePath false path with
                            | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                            | Ok _ ->
                                if openCount () >= maxRpcOpenFds then
                                    CapRpc.Error CapRpc.exhausted
                                else
                                    let existsRes =
                                        match stat grant path with
                                        | Ok st ->
                                            if st.Kind = Dir then Err IsDirectory
                                            else Ok ()
                                        | Err NotFound ->
                                            if (rights &&& rightWrite) <> 0L then
                                                write grant path [||]
                                            else
                                                Err NotFound
                                        | Err e -> Err e
                                    match existsRes with
                                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                    | Ok () ->
                                        let fd = allocFd path rights
                                        if fd <= 0L then CapRpc.Error CapRpc.exhausted
                                        else CapRpc.Word fd
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 3 "read" CapRpc.tupleKind CapRpc.bytesKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 3 ->
                    match items.[0], items.[1], items.[2] with
                    | CapRpc.Word fd, CapRpc.Word offset, CapRpc.Word len64 ->
                        if fd <= 0L || offset < 0L || len64 < 0L || len64 > int64 maxRpcReadBytes then
                            CapRpc.Error CapRpc.badType
                        else
                            let slot = findFd fd
                            if slot < 0 then CapRpc.Error CapRpc.unknown
                            elif (fds.[slot].Rights &&& rightRead) = 0L then CapRpc.Error CapRpc.denied
                            else
                                match readRange grant fds.[slot].Path offset (int len64) with
                                | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                | Ok data ->
                                    let fb = CapRpc.freezeBytes data
                                    if fb = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                                    else CapRpc.Bytes fb
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 4 "write" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 3 ->
                    match items.[0], items.[1], items.[2] with
                    | CapRpc.Word fd, CapRpc.Word offset, CapRpc.Bytes fb ->
                        if fd <= 0L || offset < 0L || offset > 0x7FFFFFFFL then
                            CapRpc.Error CapRpc.badType
                        else
                            let slot = findFd fd
                            if slot < 0 then CapRpc.Error CapRpc.unknown
                            elif (fds.[slot].Rights &&& rightWrite) = 0L then CapRpc.Error CapRpc.denied
                            else
                                match CapRpc.frozenToBytes fb with
                                | None -> CapRpc.Error CapRpc.badType
                                | Some payload when payload.Length > maxRpcWriteBytes ->
                                    CapRpc.Error CapRpc.badType
                                | Some payload when offset > 0x7FFFFFFFL - int64 payload.Length ->
                                    CapRpc.Error CapRpc.exhausted
                                | Some payload ->
                                    if payload.Length = 0 then CapRpc.Word 0L
                                    else
                                        let relPath = fds.[slot].Path
                                        match read grant relPath with
                                        | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                        | Ok curData ->
                                            let dstBase = int offset
                                            let endPos = dstBase + payload.Length
                                            let newLen = if endPos > curData.Length then endPos else curData.Length
                                            let nextData = Array.zeroCreate<byte> newLen
                                            let mutable ci = 0
                                            while ci < curData.Length do
                                                nextData.[ci] <- curData.[ci]
                                                ci <- ci + 1
                                            let mutable wi = 0
                                            while wi < payload.Length do
                                                nextData.[dstBase + wi] <- payload.[wi]
                                                wi <- wi + 1
                                            match write grant relPath nextData with
                                            | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                            | Ok () -> CapRpc.Word (int64 payload.Length)
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 5 "stat" CapRpc.textKind CapRpc.recordKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match stat grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok st ->
                        CapRpc.Record [|
                            ("is_dir", CapRpc.Bool (st.Kind = Dir))
                            ("size", CapRpc.Word st.Size)
                        |]
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 6 "close" CapRpc.wordKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Word fd ->
                    if fd <= 0L then CapRpc.Error CapRpc.badType
                    else
                        let slot = findFd fd
                        if slot < 0 then CapRpc.Error CapRpc.unknown
                        else
                            let e = fds.[slot]
                            e.Open <- false
                            e.Fd <- 0L
                            e.Path <- ""
                            e.Rights <- 0L
                            CapRpc.Empty
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 7 "unlink" CapRpc.textKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match delete grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok () -> CapRpc.Empty
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 8 "mkdir" CapRpc.textKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match mkdir grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok () -> CapRpc.Empty
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 9 "list" CapRpc.textKind CapRpc.listKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match list grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok entries ->
                        let out = Array.zeroCreate<CapRpc.Value> entries.Length
                        let mutable i = 0
                        while i < entries.Length do
                            let e = entries.[i]
                            out.[i] <- CapRpc.Record [|
                                ("name", CapRpc.Text e.Name)
                                ("is_dir", CapRpc.Bool (e.Kind = Dir))
                                ("size", CapRpc.Word e.Size)
                            |]
                            i <- i + 1
                        CapRpc.List out
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 10 "revoke" CapRpc.emptyKind CapRpc.emptyKind (fun _ ->
            localRevoked <- true
            closeAllFds ()
            revoke grant
            CapRpc.Empty)

        CapRpc.methodOf 11 "rename" CapRpc.tupleKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 2 ->
                    match items.[0], items.[1] with
                    | CapRpc.Text oldPath, CapRpc.Text newPath ->
                        match rename grant oldPath newPath with
                        | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                        | Ok () -> CapRpc.Empty
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 12 "truncate" CapRpc.tupleKind CapRpc.emptyKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 2 ->
                    match items.[0], items.[1] with
                    | CapRpc.Word fd, CapRpc.Word newSize ->
                        if fd <= 0L || newSize < 0L then CapRpc.Error CapRpc.badType
                        else
                            let slot = findFd fd
                            if slot < 0 then CapRpc.Error CapRpc.unknown
                            elif (fds.[slot].Rights &&& rightWrite) = 0L then CapRpc.Error CapRpc.denied
                            else
                                match truncate grant fds.[slot].Path newSize with
                                | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                                | Ok () -> CapRpc.Empty
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 13 "open_blob" CapRpc.textKind CapRpc.objectKind (fun arg ->
            if not (ensureLive ()) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text path ->
                    match openReadBlob grant path with
                    | Err e -> CapRpc.Error (mapScopeErrToCapRpc e)
                    | Ok blob -> blobToCapRpc blob
                | _ -> CapRpc.Error CapRpc.badType)
    |]
#endif

/// Pure in-memory BackingStore paired with its atomic file rename, truncate,
/// and on-demand range-read hooks (matching transactional JFS semantics; zero
/// ambient filesystem; safe in both host FSI and rbtc kernel builds).
let memStoreWithHooks () : struct (BackingStore * (string[] -> string[] -> ScopeResult<unit>) * (string[] -> int64 -> ScopeResult<unit>) * (string[] -> int64 -> int -> ScopeResult<byte[]>)) =
    let dirs = ResizeArray<string>()
    let filePaths = ResizeArray<string>()
    let fileData = ResizeArray<byte[]>()
    dirs.Add ""

    let joinPath (segs: string[]) : string =
        let mutable s = ""
        for i = 0 to segs.Length - 1 do
            if i > 0 then s <- s + "/"
            s <- s + segs.[i]
        s

    let parentKey (segs: string[]) : string =
        if segs.Length <= 1 then ""
        else
            let mutable s = ""
            for i = 0 to segs.Length - 2 do
                if i > 0 then s <- s + "/"
                s <- s + segs.[i]
            s

    let findDir (key: string) : int =
        let mutable found = -1
        let mutable i = 0
        while found < 0 && i < dirs.Count do
            if dirs.[i] = key then found <- i
            i <- i + 1
        found

    let findFile (key: string) : int =
        let mutable found = -1
        let mutable i = 0
        while found < 0 && i < filePaths.Count do
            if filePaths.[i] = key then found <- i
            i <- i + 1
        found

    let cloneBytes (src: byte[]) : byte[] =
        let out = Array.zeroCreate<byte> src.Length
        for i = 0 to src.Length - 1 do
            out.[i] <- src.[i]
        out

    let isDirectChild (dirKey: string) (candidate: string) : string option =
        if candidate.Length = 0 then None
        elif dirKey.Length = 0 then
            let mutable hasSlash = false
            for i = 0 to candidate.Length - 1 do
                if candidate.[i] = '/' then hasSlash <- true
            if hasSlash then None else Some candidate
        else
            let prefix = dirKey + "/"
            if candidate.Length > prefix.Length && candidate.StartsWith prefix then
                let rest = candidate.Substring prefix.Length
                let mutable hasSlash = false
                for i = 0 to rest.Length - 1 do
                    if rest.[i] = '/' then hasSlash <- true
                if hasSlash then None else Some rest
            else None

    let statPath (segs: string[]) : ScopeResult<Stat> =
        let key = joinPath segs
        if findDir key >= 0 then Ok { Kind = Dir; Size = 0L }
        else
            let fi = findFile key
            if fi >= 0 then Ok { Kind = File; Size = int64 fileData.[fi].Length }
            else Err NotFound

    let listPath (segs: string[]) : ScopeResult<DirEntry[]> =
        let key = joinPath segs
        if findDir key < 0 then
            if findFile key >= 0 then Err NotDirectory else Err NotFound
        else
            let items = ResizeArray<DirEntry>()
            for i = 0 to dirs.Count - 1 do
                match isDirectChild key dirs.[i] with
                | Some name -> items.Add { Name = name; Kind = Dir; Size = 0L }
                | None -> ()
            for i = 0 to filePaths.Count - 1 do
                match isDirectChild key filePaths.[i] with
                | Some name -> items.Add { Name = name; Kind = File; Size = int64 fileData.[i].Length }
                | None -> ()
            Ok (items.ToArray())

    let readPath (segs: string[]) : ScopeResult<byte[]> =
        let key = joinPath segs
        if findDir key >= 0 then Err IsDirectory
        else
            let fi = findFile key
            if fi >= 0 then Ok (cloneBytes fileData.[fi])
            else Err NotFound

    let writePath (segs: string[]) (data: byte[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err IsDirectory
        else
            let key = joinPath segs
            if findDir key >= 0 then Err IsDirectory
            elif findDir (parentKey segs) < 0 then Err NotFound
            else
                let fi = findFile key
                if fi >= 0 then
                    fileData.[fi] <- cloneBytes data
                else
                    filePaths.Add key
                    fileData.Add (cloneBytes data)
                Ok ()

    let deletePath (segs: string[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err InvalidPath
        else
            let key = joinPath segs
            let fi = findFile key
            if fi >= 0 then
                filePaths.RemoveAt fi
                fileData.RemoveAt fi
                Ok ()
            else
                let di = findDir key
                if di < 0 then Err NotFound
                else
                    let mutable nonEmpty = false
                    for i = 0 to dirs.Count - 1 do
                        if (isDirectChild key dirs.[i]).IsSome then nonEmpty <- true
                    for i = 0 to filePaths.Count - 1 do
                        if (isDirectChild key filePaths.[i]).IsSome then nonEmpty <- true
                    if nonEmpty then Err NotEmpty
                    else
                        dirs.RemoveAt di
                        Ok ()

    let mkdirPath (segs: string[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err AlreadyExists
        else
            let key = joinPath segs
            if findDir key >= 0 || findFile key >= 0 then Err AlreadyExists
            elif findDir (parentKey segs) < 0 then Err NotFound
            else
                dirs.Add key
                Ok ()

    let renamePath (srcSegs: string[]) (dstSegs: string[]) : ScopeResult<unit> =
        if srcSegs.Length = 0 || dstSegs.Length = 0 then Err InvalidPath
        else
            let srcKey = joinPath srcSegs
            let dstKey = joinPath dstSegs
            if findDir srcKey >= 0 then Err IsDirectory
            else
                let fi = findFile srcKey
                if fi < 0 then Err NotFound
                elif findDir (parentKey dstSegs) < 0 then Err NotFound
                elif findDir dstKey >= 0 || findFile dstKey >= 0 then Err AlreadyExists
                else
                    filePaths.[fi] <- dstKey
                    Ok ()

    let truncatePath (segs: string[]) (newSize: int64) : ScopeResult<unit> =
        if segs.Length = 0 then Err IsDirectory
        elif newSize < 0L || newSize > 0x7FFFFFFFL then Err BackendError
        else
            let key = joinPath segs
            if findDir key >= 0 then Err IsDirectory
            else
                let fi = findFile key
                if fi < 0 then Err NotFound
                else
                    let oldData = fileData.[fi]
                    let targetLen = int newSize
                    if targetLen = oldData.Length then
                        Ok ()
                    else
                        let next = Array.zeroCreate<byte> targetLen
                        let copyLen = if oldData.Length < targetLen then oldData.Length else targetLen
                        for i = 0 to copyLen - 1 do
                            next.[i] <- oldData.[i]
                        fileData.[fi] <- next
                        Ok ()

    let readRangePath (segs: string[]) (offset: int64) (len: int) : ScopeResult<byte[]> =
        if offset < 0L || len < 0 then Err BackendError
        else
            let key = joinPath segs
            if findDir key >= 0 then Err IsDirectory
            else
                let fi = findFile key
                if fi < 0 then Err NotFound
                else
                    let data = fileData.[fi]
                    let total = int64 data.Length
                    if offset > total then Err BackendError
                    elif len = 0 || offset = total then Ok [||]
                    else
                        let remLen = total - offset
                        let take = if int64 len < remLen then len else int remLen
                        let out = Array.zeroCreate<byte> take
                        let startOff = int offset
                        for i = 0 to take - 1 do
                            out.[i] <- data.[startOff + i]
                        Ok out

    let store : BackingStore =
        { Stat = statPath
          List = listPath
          ReadFile = readPath
          WriteFile = writePath
          Delete = deletePath
          Mkdir = mkdirPath }
    struct (store, renamePath, truncatePath, readRangePath)

/// Pure in-memory BackingStore paired with its atomic file rename and truncate
/// hooks (matching transactional JFS semantics; zero ambient filesystem; safe
/// in both host FSI and rbtc kernel builds).
let memStoreWithRenameAndTruncate () : struct (BackingStore * (string[] -> string[] -> ScopeResult<unit>) * (string[] -> int64 -> ScopeResult<unit>)) =
    let struct (store, renameFn, truncateFn, _) = memStoreWithHooks ()
    struct (store, renameFn, truncateFn)

/// Pure in-memory BackingStore paired with its atomic file rename hook
/// (matching transactional JFS semantics; zero ambient filesystem; safe in
/// both host FSI and rbtc kernel builds).
let memStoreWithRename () : struct (BackingStore * (string[] -> string[] -> ScopeResult<unit>)) =
    let struct (store, renameFn, _, _) = memStoreWithHooks ()
    struct (store, renameFn)

/// Pure in-memory BackingStore matching transactional JFS semantics (zero
/// ambient filesystem; safe in both host FSI and rbtc kernel builds).
let memStore () : BackingStore =
    let struct (store, _, _, _) = memStoreWithHooks ()
    store

/// Create an isolated Provider over a fresh in-memory store with rename, truncate, and range-read hooks.
let createMemProvider () : Provider =
    let struct (store, renameFn, truncateFn, readRangeFn) = memStoreWithHooks ()
    createProviderWithHooks store renameFn truncateFn readRangeFn

#if !VFS_SCOPE_HOST
// ============================================================================
// Transactional JFS BackingStore adapter (kernel IPC protocol).
// Uses FS_LOOKUP(1), FS_READ(2), FS_DELETE(5), FS_MKDIR(6), FS_RMDIR(7),
// FS_LIST(8), FS_STAT(9), and transactional FS_PUT_AT(17).
// ============================================================================
let jfsStore (fsReqRing: int) (fsRespRing: int) : BackingStore =
    let call msg =
        if ringTryWriteWake fsReqRing msg = 1 then sync (Recv fsRespRing) 0
        else
            msgRelease msg
            0

    let copyName m off (name: string) n =
        strCopyBytes name (kAdd (msgPayloadK m) (off * 1<bytes>)) (n * 1<bytes>) |> ignore

    let lookupChild dirIno (name: string) =
        let n = int (strByteLen name)
        if n <= 0 || n > maxSegmentLen then -1
        else
            let m = msgAlloc (12 + n)
            if m = 0 then -1
            else
                msgWriteI32 m 0 1 // FS_LOOKUP
                msgWriteI32 m 4 dirIno
                msgWriteI32 m 8 n
                copyName m 12 name n
                let r = call m
                if r <= 0 then -1
                else
                    let st = msgReadI32 r 0
                    let ino = if st = 1 then msgReadI32 r 4 else -1
                    msgRelease r
                    ino

    let resolve (segs: string[]) =
        let mutable ino = 1 // JFS root inode
        let mutable i = 0
        while i < segs.Length && ino > 0 do
            ino <- lookupChild ino segs.[i]
            i <- i + 1
        ino

    let statIno ino : ScopeResult<Stat> =
        let m = msgAlloc 8
        if m = 0 then Err BackendError
        else
            msgWriteI32 m 0 9 // FS_STAT
            msgWriteI32 m 4 ino
            let r = call m
            if r <= 0 then Err BackendError
            else
                let st = msgReadI32 r 0
                let typ = if st = 1 then msgReadI32 r 4 else 0
                let sz = if st = 1 then u32ToI64 (msgReadI32 r 8) else 0L
                msgRelease r
                if st <> 1 then Err NotFound
                elif typ = jfsTypeDir then Ok { Kind = Dir; Size = sz }
                elif typ = jfsTypeFile then Ok { Kind = File; Size = sz }
                else Err BackendError

    let statPath (segs: string[]) =
        let ino = resolve segs
        if ino <= 0 then Err NotFound else statIno ino

    let listPath (segs: string[]) : ScopeResult<DirEntry[]> =
        let dirIno = resolve segs
        if dirIno <= 0 then Err NotFound
        else
            match statIno dirIno with
            | Err e -> Err e
            | Ok s when s.Kind <> Dir -> Err NotDirectory
            | Ok _ ->
                let m = msgAlloc 8
                if m = 0 then Err BackendError
                else
                    msgWriteI32 m 0 8 // FS_LIST
                    msgWriteI32 m 4 dirIno
                    let r = call m
                    if r <= 0 then Err BackendError
                    else
                        let st = msgReadI32 r 0
                        let rawCount = if st = 1 then msgReadI32 r 4 else 0
                        if st <> 1 then
                            msgRelease r
                            Err BackendError
                        else
                            let rp = kAdd (msgPayloadK r) 8<bytes>
                            let tmp = Array.zeroCreate<DirEntry> rawCount
                            let mutable kept = 0
                            let mutable statFailed = false
                            for i = 0 to rawCount - 1 do
                                if not statFailed then
                                    let off = i * 64
                                    let cIno = kRd32 rp (off * 1<bytes>)
                                    let cTyp = kRd16 rp ((off + 4) * 1<bytes>)
                                    let cLen = kRd16 rp ((off + 6) * 1<bytes>) &&& 0xFFFF
                                    let name = strFromBytes (kAdd rp ((off + 8) * 1<bytes>)) (cLen * 1<bytes>)
                                    if name <> "." && name <> ".." then
                                        let kind = if cTyp = jfsTypeDir then Dir else File
                                        if kind = Dir then
                                            tmp.[kept] <- { Name = name; Kind = kind; Size = 0L }
                                            kept <- kept + 1
                                        else
                                            match statIno cIno with
                                            | Ok cs ->
                                                tmp.[kept] <- { Name = name; Kind = kind; Size = cs.Size }
                                                kept <- kept + 1
                                            | Err _ -> statFailed <- true
                            msgRelease r
                            if statFailed then Err BackendError
                            else Ok (if kept = rawCount then tmp else Array.sub tmp 0 kept)

    let readPath (segs: string[]) : ScopeResult<byte[]> =
        let ino = resolve segs
        if ino <= 0 then Err NotFound
        else
            match statIno ino with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok s ->
                if s.Size = 0L then Ok [||]
                elif s.Size > int64 jfsPutLimit then Err BackendError
                else
                    let want = int s.Size
                    let m = msgAlloc 16
                    if m = 0 then Err BackendError
                    else
                        ringSetReader fsRespRing
                        msgWriteI32 m 0 2 // FS_READ
                        msgWriteI32 m 4 ino
                        msgWriteI32 m 8 0
                        msgWriteI32 m 12 want
                        let r = call m
                        if r <= 0 then Err BackendError
                        else
                            let st = msgReadI32 r 0
                            let got = if st = 1 then msgReadI32 r 4 else 0
                            let h = if st = 1 then msgReadI32 r 8 else 0
                            msgRelease r
                            if st <> 1 || h = 0 || bufTakeFrom h (ringReaderSerial fsReqRing) <> 1 then
                                Err BackendError
                            else
                                let out = Array.zeroCreate<byte> got
                                let mutable off = 0
                                while off < got do
                                    let span = min (got - off) (bufSpan h off)
                                    let src = bufAtPtr h off span
                                    for j = 0 to span - 1 do
                                        out.[off + j] <- byte (kRd8 src (j * 1<bytes>))
                                    off <- off + span
                                bufRelease h
                                Ok out

    let writePath (segs: string[]) (data: byte[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err InvalidPath
        elif data.Length > jfsPutLimit then Err BackendError
        else
            let parent = Array.sub segs 0 (segs.Length - 1)
            let name = segs.[segs.Length - 1]
            let dirIno = resolve parent
            if dirIno <= 0 then Err NotFound
            else
                let n = int (strByteLen name)
                let h = bufAlloc (max 1 data.Length)
                if h = 0 then Err BackendError
                else
                    let len = data.Length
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
                    let m = msgAlloc (16 + n)
                    if m = 0 then
                        bufRelease h
                        Err BackendError
                    else
                        msgWriteI32 m 0 FS_PUT_AT
                        msgWriteI32 m 4 dirIno
                        msgWriteI32 m 8 n
                        msgWriteI32 m 12 h
                        copyName m 16 name n
                        if fsTrySendBufMsg fsReqRing m h <> 1 then
                            bufRelease h
                            msgRelease m
                            Err BackendError
                        else
                            let r = sync (Recv fsRespRing) 0
                            if r <= 0 then Err BackendError
                            else
                                let ok = msgReadI32 r 0 = 1
                                msgRelease r
                                if ok then Ok () else Err BackendError

    let deletePath (segs: string[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err InvalidPath
        else
            let parent = Array.sub segs 0 (segs.Length - 1)
            let name = segs.[segs.Length - 1]
            let dirIno = resolve parent
            if dirIno <= 0 then Err NotFound
            else
                let targetIno = lookupChild dirIno name
                if targetIno <= 0 then Err NotFound
                else
                    match statIno targetIno with
                    | Err e -> Err e
                    | Ok s ->
                        let op = if s.Kind = Dir then 7 else 5 // FS_RMDIR / FS_DELETE
                        let n = int (strByteLen name)
                        let m = msgAlloc (12 + n)
                        if m = 0 then Err BackendError
                        else
                            msgWriteI32 m 0 op
                            msgWriteI32 m 4 dirIno
                            msgWriteI32 m 8 n
                            copyName m 12 name n
                            let r = call m
                            if r <= 0 then Err BackendError
                            else
                                let ok = msgReadI32 r 0 = 1
                                msgRelease r
                                if ok then Ok ()
                                elif s.Kind = Dir then Err NotEmpty
                                else Err BackendError

    let mkdirPath (segs: string[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err AlreadyExists
        else
            let parent = Array.sub segs 0 (segs.Length - 1)
            let name = segs.[segs.Length - 1]
            let dirIno = resolve parent
            if dirIno <= 0 then Err NotFound
            else
                let n = int (strByteLen name)
                let m = msgAlloc (12 + n)
                if m = 0 then Err BackendError
                else
                    msgWriteI32 m 0 6 // FS_MKDIR
                    msgWriteI32 m 4 dirIno
                    msgWriteI32 m 8 n
                    copyName m 12 name n
                    let r = call m
                    if r <= 0 then Err BackendError
                    else
                        let ok = msgReadI32 r 0 = 1
                        msgRelease r
                        if ok then Ok () else Err BackendError

    { Stat = statPath
      List = listPath
      ReadFile = readPath
      WriteFile = writePath
      Delete = deletePath
      Mkdir = mkdirPath }

/// On-demand JFS range-read hook issuing FS_READ(2) for `[offset, offset + len)`
/// without pinning the entire file in RAM.
let jfsReadRange (fsReqRing: int) (fsRespRing: int) : string[] -> int64 -> int -> ScopeResult<byte[]> =
    let call msg =
        if ringTryWriteWake fsReqRing msg = 1 then sync (Recv fsRespRing) 0
        else
            msgRelease msg
            0

    let copyName m off (name: string) n =
        strCopyBytes name (kAdd (msgPayloadK m) (off * 1<bytes>)) (n * 1<bytes>) |> ignore

    let lookupChild dirIno (name: string) =
        let n = int (strByteLen name)
        if n <= 0 || n > maxSegmentLen then -1
        else
            let m = msgAlloc (12 + n)
            if m = 0 then -1
            else
                msgWriteI32 m 0 1 // FS_LOOKUP
                msgWriteI32 m 4 dirIno
                msgWriteI32 m 8 n
                copyName m 12 name n
                let r = call m
                if r <= 0 then -1
                else
                    let st = msgReadI32 r 0
                    let ino = if st = 1 then msgReadI32 r 4 else -1
                    msgRelease r
                    ino

    let resolve (segs: string[]) =
        let mutable ino = 1
        let mutable i = 0
        while i < segs.Length && ino > 0 do
            ino <- lookupChild ino segs.[i]
            i <- i + 1
        ino

    let statIno ino : ScopeResult<Stat> =
        let m = msgAlloc 8
        if m = 0 then Err BackendError
        else
            msgWriteI32 m 0 9 // FS_STAT
            msgWriteI32 m 4 ino
            let r = call m
            if r <= 0 then Err BackendError
            else
                let st = msgReadI32 r 0
                let typ = if st = 1 then msgReadI32 r 4 else 0
                let sz = if st = 1 then u32ToI64 (msgReadI32 r 8) else 0L
                msgRelease r
                if st <> 1 then Err NotFound
                elif typ = jfsTypeDir then Ok { Kind = Dir; Size = sz }
                elif typ = jfsTypeFile then Ok { Kind = File; Size = sz }
                else Err BackendError

    fun (segs: string[]) (offset: int64) (len: int) ->
        if offset < 0L || len < 0 || offset > 0x7FFFFFFFL then Err BackendError
        else
            let ino = resolve segs
            if ino <= 0 then Err NotFound
            else
                match statIno ino with
                | Err e -> Err e
                | Ok s when s.Kind = Dir -> Err IsDirectory
                | Ok s ->
                    if offset > s.Size then Err BackendError
                    elif len = 0 || offset = s.Size then Ok [||]
                    else
                        let remLen = s.Size - offset
                        let want = if int64 len < remLen then len else int remLen
                        if want > jfsPutLimit then Err BackendError
                        else
                            let m = msgAlloc 16
                            if m = 0 then Err BackendError
                            else
                                ringSetReader fsRespRing
                                msgWriteI32 m 0 2 // FS_READ
                                msgWriteI32 m 4 ino
                                msgWriteI32 m 8 (int offset)
                                msgWriteI32 m 12 want
                                let r = call m
                                if r <= 0 then Err BackendError
                                else
                                    let st = msgReadI32 r 0
                                    let got = if st = 1 then msgReadI32 r 4 else 0
                                    let h = if st = 1 then msgReadI32 r 8 else 0
                                    msgRelease r
                                    if st <> 1 || h = 0 || bufTakeFrom h (ringReaderSerial fsReqRing) <> 1 then
                                        Err BackendError
                                    else
                                        let out = Array.zeroCreate<byte> got
                                        let mutable off = 0
                                        while off < got do
                                            let span = min (got - off) (bufSpan h off)
                                            let src = bufAtPtr h off span
                                            for j = 0 to span - 1 do
                                                out.[off + j] <- byte (kRd8 src (j * 1<bytes>))
                                            off <- off + span
                                        bufRelease h
                                        Ok out
#endif

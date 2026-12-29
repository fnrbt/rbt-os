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
// Pure reusable core: no Blob, CapRpc, or OS dependencies, so host scripts can
// load this file alone. Layers over any BackingStore adapter matching atomic
// whole-file semantics (transactional JFS via VolumeStore.volumeProvider).
// Blob/1 and Vfs/1 adapters live in services/storage/vfs_scope.fs.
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
    WriteRangeFn: (string[] -> int64 -> byte[] -> ScopeResult<int>) option
    ReplaceFn: (string[] -> string[] -> ScopeResult<unit>) option
    FlushFn: (unit -> bool) option
    LiveFn: (unit -> bool) option
    /// Pure query: may anything at or beneath this store path be mutated?
    MayWrite: string[] -> bool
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
let maxSegmentLen = 255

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
///   - segments longer than 255 bytes (JFS dirent limit) or depth > 32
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

let private providerLive (provider: Provider) : bool =
    if provider.Retired then false
    else
        match provider.LiveFn with
        | Some live -> live () && not provider.Retired
        | None -> true

let private checkLive (grant: Grant) : bool =
    providerLive grant.Scope &&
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

/// Authority to mutate a store path: liveness, lease rights, provider policy.
let private checkWrite (grant: Grant) (target: string[]) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) || not (grant.Scope.MayWrite target) then Err Denied
    else Ok ()

/// Resolve a grant-relative path to a store path the grant may mutate.
let private writeTarget (grant: Grant) (path: string) : ScopeResult<string[]> =
    match validatePath false path with
    | Err e -> Err e
    | Ok rel ->
        let target = concatSegments grant.Lease.Root rel
        match checkWrite grant target with
        | Err e -> Err e
        | Ok () -> Ok target

let private statTarget (store: BackingStore) (target: string[]) : ScopeResult<Stat> =
    match store.Stat target with
    | Ok s when s.Size < 0L -> Err BackendError
    | result -> result

let private verifyDirExists (store: BackingStore) (root: string[]) : ScopeResult<unit> =
    match statTarget store root with
    | Ok s ->
        match s.Kind with
        | Dir -> Ok ()
        | File -> Err NotDirectory
    | Err e -> Err e

// A listed directory is only descended into when its name is one real path
// component, so a malformed listing cannot redirect the walk elsewhere.
let private isComponent (name: string) : bool =
    let mutable ok = name <> "" && name <> "." && name <> ".."
    let mutable i = 0
    while ok && i < name.Length do
        let c = int name.[i]
        if c = 0 || c = 47 then ok <- false
        i <- i + 1
    ok

// Recursively compute authoritative byte and entry usage for a subtree.
// Entries count all files and subdirectories below root (excluding root itself).
// Uses an explicit stack (no unbounded recursion).
let private measureUsage (store: BackingStore) (root: string[]) : ScopeResult<struct (int64 * int64)> =
    let mutable stack = [| root |]
    let mutable sp = 1
    let mutable usedBytes = 0L
    let mutable usedEntries = 0L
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
                usedEntries <- usedEntries + 1L
                match e.Kind with
                | _ when e.Size < 0L -> failed <- Some BackendError
                | File ->
                    if e.Size > 0x7FFFFFFFFFFFFFFFL - usedBytes then failed <- Some BackendError
                    else usedBytes <- usedBytes + e.Size
                | Dir when not (isComponent e.Name) -> failed <- Some BackendError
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

// Only growth is charged. A lease is measured only when it bounds a dimension
// that grows; the maximum quota value means unlimited.
let private checkQuotaChain (store: BackingStore) (lease: Lease) (deltaBytes: int64) (deltaEntries: int) : ScopeResult<unit> =
    let mutable cur = Some lease
    let mutable err : ScopeError option = None
    let mutable doneWalk = false
    while not doneWalk && err = None do
        match cur with
        | None -> doneWalk <- true
        | Some l ->
            let chargeBytes = deltaBytes > 0L && l.ByteQuota <> 0x7FFFFFFFFFFFFFFFL
            let chargeEntries = deltaEntries > 0 && l.EntryQuota <> 0x7FFFFFFF
            if not chargeBytes && not chargeEntries then cur <- l.Parent
            else
                match measureUsage store l.Root with
                | Err e -> err <- Some e
                | Ok (struct (usedBytes, usedEntries)) ->
                    if chargeBytes && usedBytes > l.ByteQuota - deltaBytes then
                        err <- Some QuotaExceeded
                    elif chargeEntries && usedEntries > int64 (l.EntryQuota - deltaEntries) then
                        err <- Some EntryLimitExceeded
                    else
                        cur <- l.Parent
    match err with
    | Some e -> Err e
    | None -> Ok ()

/// Check quotas for growth at `target`, then authority again: store callbacks
/// may have changed it since the operation began.
let private checkGrowth (grant: Grant) (target: string[]) (deltaBytes: int64) (deltaEntries: int) : ScopeResult<unit> =
    match checkQuotaChain grant.Scope.Store grant.Lease deltaBytes deltaEntries with
    | Err e -> Err e
    | Ok () -> checkWrite grant target

/// Create an isolated scoped VFS provider over a BackingStore without optional rename/truncate/readRange hooks.
let createProvider (store: BackingStore) : Provider =
    { Store = store
      HasRename = false
      RenameFn = (fun _ _ -> Err BackendError)
      HasTruncate = false
      TruncateFn = (fun _ _ -> Err BackendError)
      HasReadRange = false
      ReadRangeFn = (fun _ _ _ -> Err BackendError)
      WriteRangeFn = None
      ReplaceFn = None
      FlushFn = None
      LiveFn = None
      MayWrite = (fun _ -> true)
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
      WriteRangeFn = None
      ReplaceFn = None
      FlushFn = None
      LiveFn = None
      MayWrite = (fun _ -> true)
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
      WriteRangeFn = None
      ReplaceFn = None
      FlushFn = None
      LiveFn = None
      MayWrite = (fun _ -> true)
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
      WriteRangeFn = None
      ReplaceFn = None
      FlushFn = None
      LiveFn = None
      MayWrite = (fun _ -> true)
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
      WriteRangeFn = None
      ReplaceFn = None
      FlushFn = None
      LiveFn = None
      MayWrite = (fun _ -> true)
      NextGen = 1L
      Retired = false }

/// Create a provider with range reads, range writes and truncate, but no rename,
/// atomic replacement or flush.
let createRangeProvider
    (store: BackingStore)
    (readRange: string[] -> int64 -> int -> ScopeResult<byte[]>)
    (writeRange: string[] -> int64 -> byte[] -> ScopeResult<int>)
    (truncate: string[] -> int64 -> ScopeResult<unit>)
    : Provider =
    let provider = createProviderWithReadRange store readRange
    { provider with HasTruncate = true; TruncateFn = truncate; WriteRangeFn = Some writeRange }

/// Retire the provider, immediately invalidating all grants it issued.
let retire (provider: Provider) : unit =
    provider.Retired <- true

/// Derive a provider over the same store whose grants are live only while
/// `live ()` holds and the original provider is live. Retiring the original
/// (or failing its own liveness callback) invalidates derived grants; retiring
/// the derived provider leaves the original untouched.
let withLiveness (live: unit -> bool) (provider: Provider) : Provider =
    { provider with LiveFn = Some (fun () -> providerLive provider && live ()) }

/// Derive a provider that additionally requires `mayWrite path` for every
/// mutation. Policies only accumulate, so a derived provider never gains
/// authority. The callback gets a store path, is asked on each operation, and
/// must not mutate anything. Liveness follows the original, as in withLiveness.
let withWritePolicy (mayWrite: string[] -> bool) (provider: Provider) : Provider =
    let derived = withLiveness (fun () -> true) provider
    { derived with MayWrite = (fun segs -> provider.MayWrite segs && mayWrite segs) }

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
    if not (providerLive provider) then Err Revoked
    elif byteQuota < 0L || entryQuota < 0 then Err Denied
    else
        match validatePath true subdir with
        | Err e -> Err e
        | Ok root ->
            match verifyDirExists provider.Store root with
            | Err e -> Err e
            | Ok () when not (providerLive provider) -> Err Revoked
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
            | Ok () when not (checkLive parent) -> Err Revoked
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

/// canWriteAt for grant-relative components, which may be deeper than one path string.
let canWriteSegments (grant: Grant) (segs: string[]) : bool =
    let mutable valid = true
    for i = 0 to segs.Length - 1 do
        if not (isComponent segs.[i]) then valid <- false
    valid &&
    (match checkWrite grant (concatSegments grant.Lease.Root segs) with
     | Ok () -> true
     | Err _ -> false)

/// Whether the grant currently has authority to mutate at or beneath `path`
/// ("" is the grant root). Never touches the store, so it says nothing about
/// existence, quotas, or directories protected as mount points.
let canWriteAt (grant: Grant) (path: string) : bool =
    match validatePath true path with
    | Ok segs -> canWriteSegments grant segs
    | Err _ -> false

let supportsRangeWrites (grant: Grant) = grant.Scope.WriteRangeFn.IsSome

/// Synchronous stores have no queued writes. A mounted volume additionally
/// waits for a device flush so callers can observe deferred write errors.
let flush (grant: Grant) =
    if not (checkLive grant) then Err Revoked
    else
        match grant.Scope.FlushFn with
        | Some barrier when not (barrier ()) -> Err BackendError
        | _ -> Ok ()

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
            match grant.Scope.Store.List target with
            | Err e -> Err e
            | Ok entries ->
                let mutable valid = true
                for i = 0 to entries.Length - 1 do
                    if entries.[i].Size < 0L then valid <- false
                if valid then Ok entries else Err BackendError

let stat (grant: Grant) (path: string) : ScopeResult<Stat> =
    if not (checkLive grant) then Err Revoked
    else
        match validatePath true path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            statTarget grant.Scope.Store target

let read (grant: Grant) (path: string) : ScopeResult<byte[]> =
    if not (checkLive grant) then Err Revoked
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            grant.Scope.Store.ReadFile target

/// Read a byte window `[offset, offset + len)` from a regular file within the grant.
/// Windows are clamped to the file size. Providers without a range-read hook
/// return BackendError; the file is never read whole on the caller's behalf.
let readRange (grant: Grant) (path: string) (offset: int64) (len: int) : ScopeResult<byte[]> =
    if not (checkLive grant) then Err Revoked
    elif offset < 0L || len < 0 then Err BackendError
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            match statTarget grant.Scope.Store target with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok _ when not (checkLive grant) -> Err Revoked
            | Ok s ->
                if len = 0 || offset >= s.Size then Ok [||]
                elif not grant.Scope.HasReadRange then Err BackendError
                else
                    let want = int (min (int64 len) (s.Size - offset))
                    match grant.Scope.ReadRangeFn target offset want with
                    | Ok data when data.Length > want -> Err BackendError
                    | result -> result

let write (grant: Grant) (path: string) (data: byte[]) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    else
        match writeTarget grant path with
        | Err e -> Err e
        | Ok target ->
            let store = grant.Scope.Store
            let existing =
                match statTarget store target with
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
                match checkGrowth grant target deltaBytes deltaEntries with
                | Err e -> Err e
                | Ok () -> store.WriteFile target data

/// Update an existing regular file in place. Providers without a range-write
/// hook return BackendError; the file is never rewritten whole.
/// Charge the entire logical growth, including any sparse gap, before writing.
/// Returns the committed prefix length, which may be short on a full volume.
let writeRange (grant: Grant) (path: string) (offset: int64) (data: byte[]) : ScopeResult<int> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    elif offset < 0L || offset > 0x7FFFFFFFFFFFFFFFL - int64 data.Length then Err BackendError
    else
        match writeTarget grant path with
        | Err e -> Err e
        | Ok target ->
            let store = grant.Scope.Store
            match statTarget store target with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok _ when data.Length = 0 -> Ok 0
            | Ok s ->
                match grant.Scope.WriteRangeFn with
                | None -> Err BackendError
                | Some writeAt ->
                    let growth = max s.Size (offset + int64 data.Length) - s.Size
                    match checkGrowth grant target growth 0 with
                    | Err e -> Err e
                    | Ok () ->
                        match writeAt target offset data with
                        | Ok n when n < 0 || n > data.Length -> Err BackendError
                        | result -> result

let delete (grant: Grant) (path: string) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    else
        match writeTarget grant path with
        | Err e -> Err e
        | Ok target ->
            grant.Scope.Store.Delete target

let mkdir (grant: Grant) (path: string) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    else
        match writeTarget grant path with
        | Err e -> Err e
        | Ok target ->
            let store = grant.Scope.Store
            match statTarget store target with
            | Ok _ -> Err AlreadyExists
            | Err NotFound ->
                match checkGrowth grant target 0L 1 with
                | Err e -> Err e
                | Ok () -> store.Mkdir target
            | Err e -> Err e

// Both paths use the same lease. Moving a file never increases usage, even
// when replacing another file. The store checks no-clobber at commit time.
let private moveFile replace (grant: Grant) (oldPath: string) (newPath: string) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    elif not (hasWriteRight grant.Lease) then Err Denied
    elif not grant.Scope.HasRename then Err BackendError
    else
        match writeTarget grant oldPath with
        | Err e -> Err e
        | Ok src ->
            match writeTarget grant newPath with
            | Err e -> Err e
            | Ok dst ->
                let store = grant.Scope.Store
                match statTarget store src with
                | Err e -> Err e
                | Ok s when s.Kind = Dir -> Err IsDirectory
                | Ok _ ->
                    match statTarget store dst with
                    | Ok _ when not replace -> Err AlreadyExists
                    | Ok d when d.Kind = Dir -> Err IsDirectory
                    | Err e when e <> NotFound -> Err e
                    | Ok _ | Err _ ->
                        match checkWrite grant src with
                        | Err e -> Err e
                        | Ok () ->
                            match checkWrite grant dst with
                            | Err e -> Err e
                            | Ok () ->
                                match grant.Scope.ReplaceFn with
                                | Some move when replace -> move src dst
                                | _ -> grant.Scope.RenameFn src dst

let rename grant oldPath newPath = moveFile false grant oldPath newPath
let renameReplace grant oldPath newPath = moveFile true grant oldPath newPath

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
        match writeTarget grant path with
        | Err e -> Err e
        | Ok target ->
            let store = grant.Scope.Store
            match statTarget store target with
            | Err e -> Err e
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok s ->
                match checkGrowth grant target (newSize - s.Size) 0 with
                | Err e -> Err e
                | Ok () -> grant.Scope.TruncateFn target newSize

// Sparse in-memory file contents: fixed-size pages ordered by index. Missing
// pages read as zero, and bytes past the end of the last page's data are always
// zero, so extending a file only changes its length.
[<Literal>]
let private memPageSize = 4096

// Largest byte[] the .NET host can allocate; longer contents need range reads.
[<Literal>]
let private memMaxArray = 0x7FFFFFC7

type private MemPage = { PageIndex: int64; PageBytes: byte[] }

type private MemData = { mutable ByteLength: int64; Pages: ResizeArray<MemPage> }

// First slot whose page index is >= index.
let private memPageSlot (pages: ResizeArray<MemPage>) (index: int64) : int =
    let mutable lo = 0
    let mutable hi = pages.Count
    // Sequential appends land past the last page.
    if hi > 0 && pages.[hi - 1].PageIndex < index then lo <- hi
    while lo < hi do
        let mid = lo + (hi - lo) / 2
        if pages.[mid].PageIndex < index then lo <- mid + 1 else hi <- mid
    lo

// The caller has clamped [offset, offset + len) to the file length.
let private memReadSlice (file: MemData) (offset: int64) (len: int) : byte[] =
    let out = Array.zeroCreate<byte> len
    let stop = offset + int64 len
    let mutable slot = memPageSlot file.Pages (offset / int64 memPageSize)
    let mutable more = len > 0
    while more && slot < file.Pages.Count do
        let page = file.Pages.[slot]
        let pageStart = page.PageIndex * int64 memPageSize
        if pageStart >= stop then more <- false
        else
            let from = max offset pageStart
            let inPage = int (from - pageStart)
            let n = int (min (int64 (memPageSize - inPage)) (stop - from))
            Array.blit page.PageBytes inPage out (int (from - offset)) n
            slot <- slot + 1
    out

// The caller has checked that offset + data.Length does not overflow.
let private memWriteSlice (file: MemData) (offset: int64) (data: byte[]) : unit =
    let mutable written = 0
    let mutable slot = memPageSlot file.Pages (offset / int64 memPageSize)
    while written < data.Length do
        let pos = offset + int64 written
        let index = pos / int64 memPageSize
        let inPage = int (pos % int64 memPageSize)
        let n = min (memPageSize - inPage) (data.Length - written)
        if slot >= file.Pages.Count then
            file.Pages.Add { PageIndex = index; PageBytes = Array.zeroCreate<byte> memPageSize }
        elif file.Pages.[slot].PageIndex <> index then
            file.Pages.Insert (slot, { PageIndex = index; PageBytes = Array.zeroCreate<byte> memPageSize })
        Array.blit data written file.Pages.[slot].PageBytes inPage n
        written <- written + n
        slot <- slot + 1
    let stop = offset + int64 data.Length
    if data.Length > 0 && stop > file.ByteLength then file.ByteLength <- stop

let private memResize (file: MemData) (newSize: int64) : unit =
    if newSize < file.ByteLength then
        let lastIndex = newSize / int64 memPageSize
        let tail = int (newSize % int64 memPageSize)
        let firstDropped = if tail = 0 then lastIndex else lastIndex + 1L
        while file.Pages.Count > 0 && file.Pages.[file.Pages.Count - 1].PageIndex >= firstDropped do
            file.Pages.RemoveAt (file.Pages.Count - 1)
        if tail > 0 && file.Pages.Count > 0 then
            let page = file.Pages.[file.Pages.Count - 1]
            if page.PageIndex = lastIndex then
                for i = tail to memPageSize - 1 do page.PageBytes.[i] <- 0uy
    file.ByteLength <- newSize

let private memFromBytes (data: byte[]) : MemData =
    let file = { ByteLength = 0L; Pages = ResizeArray<MemPage>() }
    memWriteSlice file 0L data
    file

/// Pure in-memory BackingStore paired with its atomic file rename, truncate,
/// and range-read/write hooks (matching transactional JFS semantics; zero
/// ambient filesystem; safe in both host FSI and rbtc kernel builds).
let private memStoreCore () =
    let dirs = ResizeArray<string>()
    let filePaths = ResizeArray<string>()
    let fileData = ResizeArray<MemData>()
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
            if fi >= 0 then Ok { Kind = File; Size = fileData.[fi].ByteLength }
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
                | Some name -> items.Add { Name = name; Kind = File; Size = fileData.[i].ByteLength }
                | None -> ()
            Ok (items.ToArray())

    let readPath (segs: string[]) : ScopeResult<byte[]> =
        let key = joinPath segs
        if findDir key >= 0 then Err IsDirectory
        else
            let fi = findFile key
            if fi < 0 then Err NotFound
            else
                let file = fileData.[fi]
                if file.ByteLength > int64 memMaxArray then Err BackendError
                else Ok (memReadSlice file 0L (int file.ByteLength))

    let writePath (segs: string[]) (data: byte[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err IsDirectory
        else
            let key = joinPath segs
            if findDir key >= 0 then Err IsDirectory
            elif findDir (parentKey segs) < 0 then Err NotFound
            else
                let fi = findFile key
                if fi >= 0 then
                    fileData.[fi] <- memFromBytes data
                else
                    filePaths.Add key
                    fileData.Add (memFromBytes data)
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

    let renamePath replace (srcSegs: string[]) (dstSegs: string[]) : ScopeResult<unit> =
        if srcSegs.Length = 0 || dstSegs.Length = 0 then Err InvalidPath
        else
            let srcKey = joinPath srcSegs
            let dstKey = joinPath dstSegs
            if findDir srcKey >= 0 then Err IsDirectory
            else
                let fi = findFile srcKey
                if fi < 0 then Err NotFound
                elif findDir (parentKey dstSegs) < 0 then Err NotFound
                elif findDir dstKey >= 0 then Err AlreadyExists
                else
                    let di = findFile dstKey
                    if di < 0 then
                        filePaths.[fi] <- dstKey
                        Ok ()
                    elif not replace then Err AlreadyExists
                    elif di = fi then Ok ()
                    else
                        fileData.[di] <- fileData.[fi]
                        fileData.RemoveAt fi
                        filePaths.RemoveAt fi
                        Ok ()

    let truncatePath (segs: string[]) (newSize: int64) : ScopeResult<unit> =
        if segs.Length = 0 then Err IsDirectory
        elif newSize < 0L then Err BackendError
        else
            let key = joinPath segs
            if findDir key >= 0 then Err IsDirectory
            else
                let fi = findFile key
                if fi < 0 then Err NotFound
                else
                    memResize fileData.[fi] newSize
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
                    let file = fileData.[fi]
                    if offset > file.ByteLength then Err BackendError
                    else
                        let take = min (int64 len) (file.ByteLength - offset)
                        if take > int64 memMaxArray then Err BackendError
                        else Ok (memReadSlice file offset (int take))

    let writeRangePath (segs: string[]) (offset: int64) (data: byte[]) : ScopeResult<int> =
        if offset < 0L || offset > 0x7FFFFFFFFFFFFFFFL - int64 data.Length then Err BackendError
        else
            let key = joinPath segs
            if findDir key >= 0 then Err IsDirectory
            else
                let fi = findFile key
                if fi < 0 then Err NotFound
                else
                    memWriteSlice fileData.[fi] offset data
                    Ok data.Length

    let store : BackingStore =
        { Stat = statPath
          List = listPath
          ReadFile = readPath
          WriteFile = writePath
          Delete = deletePath
          Mkdir = mkdirPath }
    struct (store, renamePath, truncatePath, readRangePath, writeRangePath)

let memStoreWithHooks () =
    let struct (store, move, truncateFn, readRangeFn, _) = memStoreCore ()
    struct (store, move false, truncateFn, readRangeFn)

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

/// Create an isolated Provider over a fresh in-memory store with rename, truncate, and range-read/write hooks.
let createMemProvider () : Provider =
    let struct (store, move, truncateFn, readRangeFn, writeRangeFn) = memStoreCore ()
    let provider = createProviderWithHooks store (move false) truncateFn readRangeFn
    { provider with WriteRangeFn = Some writeRangeFn; ReplaceFn = Some (move true) }

/// A durable provider must implement ordered flush, range writes and atomic replacement.
let createDurableProvider store rename truncate readRange writeRange replace flush =
    let provider = createProviderWithHooks store rename truncate readRange
    { provider with WriteRangeFn = Some writeRange; ReplaceFn = Some replace; FlushFn = Some flush }

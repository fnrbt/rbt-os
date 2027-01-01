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
// A grant can also mint opaque handles to one file for a client that gets no
// folder access: a pinned Document with atomic drafts, a one-shot SaveTarget, a
// live OpenFile, or an imported FixedBlob. They die with the grant.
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
    | Unsupported  // the provider does not offer this operation; nothing was substituted
    | Changed      // a pinned revision or location is no longer current
    | Conflict     // a commit lost to another change, now or earlier, or re-entered a busy draft
    | Uncertain    // a commit may or may not have been published
    | Closed       // this handle was closed, aborted or already used
    | InvalidRange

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

type SaveMode =
    | CreateOnly
    | ReplaceExisting

type DocumentCapabilities = {
    OpenFile: bool
    ImportBlob: bool
    ReadDocument: bool
    EditDocument: bool
    CreateTarget: bool
    ReplaceTarget: bool
}

let noDocumentCapabilities : DocumentCapabilities =
    { OpenFile = false
      ImportBlob = false
      ReadDocument = false
      EditDocument = false
      CreateTarget = false
      ReplaceTarget = false }

/// One revision of one regular file. Revision and Slot are private to the
/// provider. Slot identifies this placement of the object at its path: it changes
/// on every rename, including away and back. A save replacement must match both
/// Slot and Revision; a document edit ignores Slot, so it survives renames.
/// Resolve returns the current absolute store path of that same object,
/// following renames, or Changed once it was deleted or recreated.
type DocumentStamp = {
    Revision: int64
    Slot: int64
    Length: int64
    Resolve: unit -> ScopeResult<string[]>
}

type DraftRange = { Offset: int64; Bytes: byte[] }

/// Keep the original prefix [0, BaseLength), zero-fill to FinalLength, then
/// overlay the ordered, disjoint Ranges. BaseLength is 0 for a save target.
type DraftPatch = {
    BaseLength: int64
    FinalLength: int64
    Ranges: DraftRange[]
    IsSave: bool
}

/// A live open object. ReadAt may return fewer bytes than requested.
type LiveFile = {
    SizeNow: unit -> ScopeResult<int64>
    ReadAt: int64 -> int -> ScopeResult<byte[]>
    Release: unit -> unit
}

/// Trusted provider hooks over absolute, validated store paths.
type DocumentHooks = {
    Capabilities: string[] -> DocumentCapabilities
    /// Ok only for an existing regular file; NotFound when absent.
    Probe: string[] -> ScopeResult<DocumentStamp>
    /// Exact bytes of an already clamped window. Must verify the object and its
    /// revision even for zero bytes, and report Changed when stale.
    ReadRevision: string[] -> DocumentStamp -> int64 -> int -> ScopeResult<byte[]>
    /// Atomically publish over the expected revision, or create exclusively when
    /// None, never replacing a file. Must call the authorize callback immediately
    /// before publication. Conflict means a mismatch and that nothing was
    /// published; an indeterminate result, such as an exclusive create that may
    /// have taken effect, must be Uncertain.
    Publish: string[] -> DocumentStamp option -> DraftPatch -> (unit -> ScopeResult<unit>) -> ScopeResult<DocumentStamp>
    OpenLive: string[] -> ScopeResult<LiveFile>
    /// A local copy the caller owns, of at most the given number of bytes.
    Import: string[] -> int -> ScopeResult<byte[]>
}

let noDocumentHooks : DocumentHooks =
    { Capabilities = (fun _ -> noDocumentCapabilities)
      Probe = (fun _ -> Err Unsupported)
      ReadRevision = (fun _ _ _ _ -> Err Unsupported)
      Publish = (fun _ _ _ _ -> Err Unsupported)
      OpenLive = (fun _ -> Err Unsupported)
      Import = (fun _ _ -> Err Unsupported) }

// Client handles. They hold only closures, so nothing about the grant, store,
// path or revision behind them is reachable from the value.
type Draft = private {
    DraftSizeFn: unit -> ScopeResult<int64>
    DraftReadFn: int64 -> int -> ScopeResult<byte[]>
    DraftWriteFn: int64 -> byte[] -> ScopeResult<unit>
    DraftTruncateFn: int64 -> ScopeResult<unit>
    DraftAbortFn: unit -> unit
    DraftCommitFn: unit -> ScopeResult<unit>
}

type Document = private {
    DocumentHolderId: int64
    DocumentAccess: Rights
    DocumentSizeFn: unit -> ScopeResult<int64>
    DocumentReadFn: int64 -> int -> ScopeResult<byte[]>
    DocumentEditFn: unit -> ScopeResult<Draft>
    DocumentDelegateFn: int64 -> Rights -> ScopeResult<Document>
    DocumentCloseFn: unit -> unit
}

type SaveTarget = private {
    TargetHolderId: int64
    TargetBeginFn: unit -> ScopeResult<Draft>
    TargetCloseFn: unit -> unit
}

type OpenFile = private {
    FileHolderId: int64
    FileSizeFn: unit -> ScopeResult<int64>
    FileReadFn: int64 -> int -> ScopeResult<byte[]>
    FileCloseFn: unit -> unit
}

type FixedBlob = private {
    BlobHolderId: int64
    BlobSizeFn: unit -> ScopeResult<int64>
    BlobReadFn: int64 -> int -> ScopeResult<byte[]>
    BlobCloseFn: unit -> unit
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
    Children: ResizeArray<Lease>
    OnRevoke: ResizeArray<unit -> unit>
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
    /// Pure query: may the folder at this store path be delegated?
    MayGrantFolder: string[] -> bool
    Documents: DocumentRoute
    /// Capture one directory incarnation; the result says whether it still stands.
    AnchorFn: (string[] -> ScopeResult<unit -> bool>) option
    RootLeases: ResizeArray<Lease>
    ChildProviders: ResizeArray<Provider>
    mutable NextGen: int64
    mutable Retired: bool
}

// Who serves documents at a store path: nobody, this provider, or the source
// grant a mount routes to. The factory's argument is the caller's liveness.
and private DocumentRoute =
    | NoDocuments
    | HookDocuments of ((unit -> bool) -> DocumentHooks)
    | MountDocuments of (string[] -> ScopeResult<DocumentMount>)

and Grant = private {
    Scope: Provider
    Lease: Lease
    Generation: int64
    Holder: int64
}

/// Where a mounted path lives in its source grant. Rebase maps current segments
/// relative to Source back to absolute outer store segments through the same
/// mount, and must refuse a shadowed, unmounted or replaced route.
and DocumentMount = {
    Source: Grant
    RelativePath: string
    Rebase: string[] -> ScopeResult<string[]>
    IsLive: unit -> bool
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

/// Check authority again before handing out what a store callback returned: a
/// folder may have been replaced or revoked meanwhile. Grants whose provider has
/// no liveness condition skip this.
let private afterStore (grant: Grant) (result: ScopeResult<'T>) : ScopeResult<'T> =
    if grant.Scope.LiveFn.IsSome && not (checkLive grant) then Err Revoked else result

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
      MayGrantFolder = (fun _ -> true)
      Documents = NoDocuments
      AnchorFn = None
      RootLeases = ResizeArray<Lease>()
      ChildProviders = ResizeArray<Provider>()
      NextGen = 1L
      Retired = false }

/// Create an isolated scoped VFS provider over a BackingStore with an atomic rename hook.
let createProviderWithRename
    (store: BackingStore)
    (renameFn: string[] -> string[] -> ScopeResult<unit>)
    : Provider =
    let provider = createProvider store
    { provider with HasRename = true; RenameFn = renameFn }

/// Create an isolated scoped VFS provider over a BackingStore with atomic rename and truncate hooks.
let createProviderWithRenameAndTruncate
    (store: BackingStore)
    (renameFn: string[] -> string[] -> ScopeResult<unit>)
    (truncateFn: string[] -> int64 -> ScopeResult<unit>)
    : Provider =
    let provider = createProviderWithRename store renameFn
    { provider with HasTruncate = true; TruncateFn = truncateFn }

/// Create an isolated scoped VFS provider over a BackingStore with an on-demand range-read hook.
let createProviderWithReadRange
    (store: BackingStore)
    (readRangeFn: string[] -> int64 -> int -> ScopeResult<byte[]>)
    : Provider =
    let provider = createProvider store
    { provider with HasReadRange = true; ReadRangeFn = readRangeFn }

/// Create an isolated scoped VFS provider with rename, truncate, and on-demand range-read hooks.
let createProviderWithHooks
    (store: BackingStore)
    (renameFn: string[] -> string[] -> ScopeResult<unit>)
    (truncateFn: string[] -> int64 -> ScopeResult<unit>)
    (readRangeFn: string[] -> int64 -> int -> ScopeResult<byte[]>)
    : Provider =
    let provider = createProviderWithRenameAndTruncate store renameFn truncateFn
    { provider with HasReadRange = true; ReadRangeFn = readRangeFn }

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

let rec private fireLeaseRevokeHooks (lease: Lease) : unit =
    let mutable i = lease.Children.Count - 1
    while i >= 0 do
        fireLeaseRevokeHooks lease.Children.[i]
        i <- i - 1
    lease.Children.Clear ()
    let mutable j = 0
    while j < lease.OnRevoke.Count do
        lease.OnRevoke.[j] ()
        j <- j + 1
    lease.OnRevoke.Clear ()

/// Retire the provider, immediately invalidating all grants it issued
/// and firing every registered revocation hook deterministically.
let rec retire (provider: Provider) : unit =
    if not provider.Retired then
        provider.Retired <- true
        let mutable c = provider.ChildProviders.Count - 1
        while c >= 0 do
            retire provider.ChildProviders.[c]
            c <- c - 1
        provider.ChildProviders.Clear ()
        let mutable i = provider.RootLeases.Count - 1
        while i >= 0 do
            fireLeaseRevokeHooks provider.RootLeases.[i]
            i <- i - 1
        provider.RootLeases.Clear ()

/// Derive a provider over the same store whose grants are live only while
/// `live ()` holds and the original provider is live. Retiring the original
/// (or failing its own liveness callback) invalidates derived grants; retiring
/// the derived provider leaves the original untouched.
let withLiveness (live: unit -> bool) (provider: Provider) : Provider =
    let derived =
        { provider with
            LiveFn = Some (fun () -> providerLive provider && live ())
            RootLeases = ResizeArray<Lease>()
            ChildProviders = ResizeArray<Provider>() }
    provider.ChildProviders.Add derived
    derived

/// Derive a provider that additionally requires `mayWrite path` for every
/// mutation. Policies only accumulate, so a derived provider never gains
/// authority. The callback gets a store path, is asked on each operation, and
/// must not mutate anything. Liveness follows the original, as in withLiveness.
let withWritePolicy (mayWrite: string[] -> bool) (provider: Provider) : Provider =
    let derived = withLiveness (fun () -> true) provider
    { derived with MayWrite = (fun segs -> provider.MayWrite segs && mayWrite segs) }

/// Derive a provider that additionally requires `mayGrant path` before a folder
/// is delegated. Policies only accumulate. Liveness follows the original.
let withFolderPolicy (mayGrant: string[] -> bool) (provider: Provider) : Provider =
    let derived = withLiveness (fun () -> true) provider
    { derived with MayGrantFolder = (fun segs -> provider.MayGrantFolder segs && mayGrant segs) }

/// Derive a provider whose document hooks are built for one handle or operation
/// at a time. The factory receives a pure callback that holds only while every
/// grant, mount and capability behind that use is live. Building hooks must not
/// touch the store, and stamps must be valid across hooks from one factory.
let withSessionDocumentHooks (make: (unit -> bool) -> DocumentHooks) (provider: Provider) : Provider =
    let derived = withLiveness (fun () -> true) provider
    { derived with Documents = HookDocuments make }

/// Derive a provider that serves documents through `hooks`.
let withDocumentHooks (hooks: DocumentHooks) (provider: Provider) : Provider =
    withSessionDocumentHooks (fun _ -> hooks) provider

/// Derive a provider that routes documents to the source grants of its mounts.
let withDocumentMount (find: string[] -> ScopeResult<DocumentMount>) (provider: Provider) : Provider =
    let derived = withLiveness (fun () -> true) provider
    { derived with Documents = MountDocuments find }

/// Derive a provider that can pin one incarnation of a directory. The captured
/// check must be cheap and pure, and fail once the directory is removed, even
/// if another takes its place. Save targets and narrowFolder require an anchor.
let withDirectoryAnchor (anchor: string[] -> ScopeResult<unit -> bool>) (provider: Provider) : Provider =
    let derived = withLiveness (fun () -> true) provider
    { derived with AnchorFn = Some anchor }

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
                    Children = ResizeArray<Lease>()
                    OnRevoke = ResizeArray<unit -> unit>()
                }
                provider.RootLeases.Add lease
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
                    Children = ResizeArray<Lease>()
                    OnRevoke = ResizeArray<unit -> unit>()
                }
                parent.Lease.Children.Add lease
                Ok { Scope = parent.Scope; Lease = lease; Generation = gen; Holder = childHolder }

/// Register a revocation callback that fires atomically when this grant, any
/// ancestor grant, or its backing provider is revoked/retired.
let registerRevokeHook (grant: Grant) (hook: unit -> unit) : ScopeResult<unit> =
    if not (checkLive grant) then Err Revoked
    else
        grant.Lease.OnRevoke.Add hook
        Ok ()

/// Revoke a grant by invalidating its generation token. Any narrowed child
/// grants derived from it are also invalidated (and their revoke hooks fired);
/// sibling and parent grants remain unaffected.
let revoke (grant: Grant) : unit =
    grant.Lease.Active <- false
    grant.Lease.Generation <- nextGeneration grant.Scope
    fireLeaseRevokeHooks grant.Lease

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
            match afterStore grant (grant.Scope.Store.List target) with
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
            afterStore grant (statTarget grant.Scope.Store target)

let read(grant: Grant) (path: string) : ScopeResult<byte[]> =
    if not (checkLive grant) then Err Revoked
    else
        match validatePath false path with
        | Err e -> Err e
        | Ok rel ->
            let target = concatSegments grant.Lease.Root rel
            afterStore grant (grant.Scope.Store.ReadFile target)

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
            | Err e -> afterStore grant (Err e)
            | Ok _ when not (checkLive grant) -> Err Revoked
            | Ok s when s.Kind = Dir -> Err IsDirectory
            | Ok s ->
                if len = 0 || offset >= s.Size then Ok [||]
                elif not grant.Scope.HasReadRange then Err BackendError
                else
                    let want = int (min (int64 len) (s.Size - offset))
                    match afterStore grant (grant.Scope.ReadRangeFn target offset want) with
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

// The last three fields are ticks of the owning store's clock: when the object
// was created, last changed, and last placed at its path. Staged drafts use none.
type private MemData = {
    mutable ByteLength: int64
    Pages: ResizeArray<MemPage>
    mutable ObjectId: int64
    mutable ObjectTick: int64
    mutable PlaceTick: int64
}

let private memEmpty () : MemData =
    { ByteLength = 0L
      Pages = ResizeArray<MemPage>()
      ObjectId = 0L
      ObjectTick = 0L
      PlaceTick = 0L }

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

// Copy [offset, offset + len), already clamped to the file length, to out.[outAt..].
// Missing pages are skipped, so out must already be zero wherever there may be one.
let private memReadInto (file: MemData) (offset: int64) (out: byte[]) (outAt: int) (len: int) : unit =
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
            Array.blit page.PageBytes inPage out (outAt + int (from - offset)) n
            slot <- slot + 1

// The caller has clamped [offset, offset + len) to the file length.
let private memReadSlice (file: MemData) (offset: int64) (len: int) : byte[] =
    let out = Array.zeroCreate<byte> len
    memReadInto file offset out 0 len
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
    let file = memEmpty ()
    memWriteSlice file 0L data
    file

// ============================================================================
// Documents, drafts, save targets, open files and imported blobs.
//
// Each handle keeps the binding it was minted with: every grant and mount from
// the caller's grant down to the provider that owns the file. Every operation
// rechecks that whole chain, and checks it again after provider callbacks.
//
// Errors: Closed means this handle was closed, aborted or used up. Revoked means
// authority above it is gone: a grant, a mount, or the handle it derives from.
// A handle that was once found revoked stays revoked. Losing a grant or mount is
// reported even by a handle that was closed first.
// ============================================================================

// Bounds a cyclic mount resolver; real layering is far shallower.
[<Literal>]
let private maxDocumentLayers = 64

[<Literal>]
let private maxDraftRange = 262144

// Outermost grant first. Mounts.[i] leads from Grants.[i] to Grants.[i + 1], and
// Places.[i] is the absolute path in the store of Grants.[i] at mint time.
type private Binding = {
    Grants: Grant[]
    Mounts: DocumentMount[]
    Places: string[][]
}

type private HandleCell = {
    mutable CellOpen: bool
    mutable CellLost: bool
    CellAbove: HandleCell option
}

let private newCell (above: HandleCell option) : HandleCell =
    { CellOpen = true; CellLost = false; CellAbove = above }

let private leafOf (places: string[][]) : string[] = places.[places.Length - 1]

let private samePath (a: string[]) (b: string[]) : bool =
    let mutable same = a.Length = b.Length
    let mutable i = 0
    while same && i < a.Length do
        if a.[i] <> b.[i] then same <- false
        i <- i + 1
    same

let private samePlaces (a: string[][]) (b: string[][]) : bool =
    let mutable same = a.Length = b.Length
    let mutable i = 0
    while same && i < a.Length do
        if not (samePath a.[i] b.[i]) then same <- false
        i <- i + 1
    same

/// Layered paths may be deeper than one path string, so check each component.
let private canonicalPath (segs: string[]) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < segs.Length do
        match validatePath false segs.[i] with
        | Ok parts -> if parts.Length <> 1 || parts.[0] <> segs.[i] then ok <- false
        | Err _ -> ok <- false
        i <- i + 1
    ok

let private isBeneath (root: string[]) (segs: string[]) : bool =
    let mutable ok = segs.Length >= root.Length
    let mutable i = 0
    while ok && i < root.Length do
        if segs.[i] <> root.[i] then ok <- false
        i <- i + 1
    ok

let private bindingLive (bound: Binding) : bool =
    let mutable live = true
    let mutable i = 0
    while live && i < bound.Grants.Length do
        if not (checkLive bound.Grants.[i]) then live <- false
        elif i < bound.Mounts.Length && not (bound.Mounts.[i].IsLive ()) then live <- false
        i <- i + 1
    live

/// Map a path in the owning store outwards through every mount. Each level must
/// stay beneath its grant's root, so a rename cannot carry authority along.
let private placesOf (allowRoot: bool) (bound: Binding) (leaf: string[]) : ScopeResult<string[][]> =
    let count = bound.Grants.Length
    let places = Array.zeroCreate<string[]> count
    places.[count - 1] <- leaf
    let mutable failed : ScopeError option = None
    let mutable i = count - 1
    while failed.IsNone && i >= 0 do
        let segs = places.[i]
        let root = bound.Grants.[i].Lease.Root
        if not (canonicalPath segs) then failed <- Some BackendError
        elif not (isBeneath root segs) then failed <- Some Denied
        elif segs.Length = root.Length && not allowRoot then failed <- Some Denied
        elif i > 0 then
            match bound.Mounts.[i - 1].Rebase (Array.sub segs root.Length (segs.Length - root.Length)) with
            | Ok outer -> places.[i - 1] <- outer
            | Err e -> failed <- Some e
        i <- i - 1
    match failed with
    | Some e -> Err e
    | None -> Ok places

/// Follow a grant-relative path through mounts, once, until a provider that
/// routes no further or for which `stop` holds.
let private bindPath (allowRoot: bool) (stop: Provider -> bool) (grant: Grant) (path: string) : ScopeResult<Binding> =
    if not (checkLive grant) then Err Revoked
    else
        match validatePath allowRoot path with
        | Err e -> Err e
        | Ok rel ->
            let grants = ResizeArray<Grant>()
            let mounts = ResizeArray<DocumentMount>()
            let places = ResizeArray<string[]>()
            grants.Add grant
            places.Add (concatSegments grant.Lease.Root rel)
            let mutable failed : ScopeError option = None
            let mutable walking = true
            while walking && failed.IsNone do
                let at = grants.Count - 1
                let provider : Provider = grants.[at].Scope
                if stop provider then walking <- false
                else
                    match provider.Documents with
                    | NoDocuments -> walking <- false
                    | HookDocuments _ -> walking <- false
                    | MountDocuments find ->
                        if grants.Count >= maxDocumentLayers then failed <- Some BackendError
                        else
                            match find places.[at] with
                            | Err e -> failed <- Some e
                            | Ok mount ->
                                match validatePath true mount.RelativePath with
                                | Err e -> failed <- Some e
                                | Ok inner ->
                                    if inner.Length = 0 && not allowRoot then failed <- Some IsDirectory
                                    else
                                        mounts.Add mount
                                        grants.Add mount.Source
                                        places.Add (concatSegments mount.Source.Lease.Root inner)
            match failed with
            | Some e -> Err e
            | None ->
                let bound : Binding =
                    { Grants = grants.ToArray()
                      Mounts = mounts.ToArray()
                      Places = places.ToArray() }
                if not (bindingLive bound) then Err Revoked
                else
                    // The way back must be the way in, or the path is shadowed.
                    match placesOf allowRoot bound (leafOf bound.Places) with
                    | Err e -> Err e
                    | Ok back ->
                        if not (samePlaces back bound.Places) then Err Denied
                        elif not (bindingLive bound) then Err Revoked
                        else Ok bound

let private bindFile (grant: Grant) (path: string) : ScopeResult<Binding> =
    bindPath false (fun _ -> false) grant path

let private leafProvider (bound: Binding) : Provider =
    bound.Grants.[bound.Grants.Length - 1].Scope

let private leafHooks (bound: Binding) (stillLive: unit -> bool) : ScopeResult<DocumentHooks> =
    match (leafProvider bound).Documents with
    | HookDocuments make -> Ok (make stillLive)
    | _ -> Err Unsupported

let private cellStatus (cell: HandleCell) (bound: Binding) : ScopeResult<unit> =
    if not cell.CellLost && not (bindingLive bound) then cell.CellLost <- true
    // Lost grants outrank this handle's own closing, which outranks the closing
    // of the handle it derives from: a finished save also closes its target.
    if not cell.CellLost && cell.CellOpen then
        let mutable cur = cell.CellAbove
        let mutable walking = true
        while walking do
            match cur with
            | None -> walking <- false
            | Some up ->
                if up.CellLost || not up.CellOpen then
                    cell.CellLost <- true
                    walking <- false
                else
                    cur <- up.CellAbove
    if cell.CellLost then Err Revoked
    elif not cell.CellOpen then Err Closed
    else Ok ()

let private cellLive (cell: HandleCell) (bound: Binding) : bool =
    match cellStatus cell bound with
    | Ok () -> true
    | Err _ -> false

/// Liveness, rights and write policy of every grant at its own current path.
let private checkWrites (bound: Binding) (places: string[][]) : ScopeResult<unit> =
    let mutable result : ScopeResult<unit> = Ok ()
    let mutable failed = false
    let mutable i = 0
    while not failed && i < bound.Grants.Length do
        match checkWrite bound.Grants.[i] places.[i] with
        | Ok () -> ()
        | Err e ->
            result <- Err e
            failed <- true
        i <- i + 1
    result

/// Quotas of every grant, each measured through its own store.
let private checkQuotas (bound: Binding) (deltaBytes: int64) (deltaEntries: int) : ScopeResult<unit> =
    let mutable result : ScopeResult<unit> = Ok ()
    let mutable failed = false
    let mutable i = 0
    while not failed && i < bound.Grants.Length do
        let grant = bound.Grants.[i]
        match checkQuotaChain grant.Scope.Store grant.Lease deltaBytes deltaEntries with
        | Ok () -> ()
        | Err e ->
            result <- Err e
            failed <- true
        i <- i + 1
    result

/// Where the stamped object is now, at every level.
let private currentPlaces (bound: Binding) (stamp: DocumentStamp) : ScopeResult<string[][]> =
    match stamp.Resolve () with
    | Err NotFound -> Err Changed
    | Err e -> Err e
    | Ok leaf -> placesOf false bound leaf

let private probeFile (hooks: DocumentHooks) (leaf: string[]) : ScopeResult<DocumentStamp> =
    match hooks.Probe leaf with
    | Err e -> Err e
    | Ok stamp -> if stamp.Length < 0L then Err BackendError else Ok stamp

/// Read an already clamped window. Zero bytes still verifies the revision.
let private readPinned (hooks: DocumentHooks) (leaf: string[]) (stamp: DocumentStamp) (offset: int64) (count: int64) : ScopeResult<byte[]> =
    if count > int64 memMaxArray then Err BackendError
    else
        match hooks.ReadRevision leaf stamp offset (int count) with
        | Err NotFound -> Err Changed
        | Err e -> Err e
        | Ok data -> if int64 data.Length <> count then Err BackendError else Ok data

// ---- Closure-backed handles ------------------------------------------------

/// Build a handle over another service. The callbacks enforce its rules.
let proxyDraft
    (size: unit -> ScopeResult<int64>)
    (read: int64 -> int -> ScopeResult<byte[]>)
    (write: int64 -> byte[] -> ScopeResult<unit>)
    (truncate: int64 -> ScopeResult<unit>)
    (abort: unit -> unit)
    (commit: unit -> ScopeResult<unit>)
    : Draft =
    { DraftSizeFn = size
      DraftReadFn = read
      DraftWriteFn = write
      DraftTruncateFn = truncate
      DraftAbortFn = abort
      DraftCommitFn = commit }

let proxyDocument
    (holder: int64)
    (rights: Rights)
    (size: unit -> ScopeResult<int64>)
    (read: int64 -> int -> ScopeResult<byte[]>)
    (beginEdit: unit -> ScopeResult<Draft>)
    (delegateTo: int64 -> Rights -> ScopeResult<Document>)
    (close: unit -> unit)
    : Document =
    { DocumentHolderId = holder
      DocumentAccess = rights
      DocumentSizeFn = size
      DocumentReadFn = read
      DocumentEditFn = beginEdit
      DocumentDelegateFn = delegateTo
      DocumentCloseFn = close }

let proxySaveTarget (holder: int64) (beginSave: unit -> ScopeResult<Draft>) (close: unit -> unit) : SaveTarget =
    { TargetHolderId = holder
      TargetBeginFn = beginSave
      TargetCloseFn = close }

let proxyOpenFile
    (holder: int64)
    (size: unit -> ScopeResult<int64>)
    (read: int64 -> int -> ScopeResult<byte[]>)
    (close: unit -> unit)
    : OpenFile =
    { FileHolderId = holder
      FileSizeFn = size
      FileReadFn = read
      FileCloseFn = close }

let proxyBlob
    (holder: int64)
    (size: unit -> ScopeResult<int64>)
    (read: int64 -> int -> ScopeResult<byte[]>)
    (close: unit -> unit)
    : FixedBlob =
    { BlobHolderId = holder
      BlobSizeFn = size
      BlobReadFn = read
      BlobCloseFn = close }

// ---- Drafts ----------------------------------------------------------------

// Staged bytes live in sparse pages; the spans say which of them were written.
// Spans are ordered and neither overlap nor touch.
type private DraftSpan = { mutable SpanStart: int64; mutable SpanStop: int64 }

type private DraftState = {
    DraftCell: HandleCell
    DraftBinding: Binding
    /// Length of the original prefix that is still visible.
    mutable KeptLength: int64
    mutable DraftLength: int64
    mutable Staged: MemData
    mutable Spans: ResizeArray<DraftSpan>
    mutable Busy: bool
    /// A document commit lost to another change. The draft can never publish;
    /// what was staged stays readable until it is aborted or loses authority.
    mutable Conflicted: bool
}

// First span that ends at or after pos.
let private spanSlot (spans: ResizeArray<DraftSpan>) (pos: int64) : int =
    let mutable lo = 0
    let mutable hi = spans.Count
    if hi > 0 && spans.[hi - 1].SpanStop < pos then lo <- hi
    while lo < hi do
        let mid = lo + (hi - lo) / 2
        if spans.[mid].SpanStop < pos then lo <- mid + 1 else hi <- mid
    lo

let private coverSpan (spans: ResizeArray<DraftSpan>) (start: int64) (stop: int64) : unit =
    let slot = spanSlot spans start
    if slot >= spans.Count then
        spans.Add { SpanStart = start; SpanStop = stop }
    elif spans.[slot].SpanStart > stop then
        spans.Insert (slot, { SpanStart = start; SpanStop = stop })
    else
        let span = spans.[slot]
        span.SpanStart <- min span.SpanStart start
        span.SpanStop <- max span.SpanStop stop
        let mutable next = slot + 1
        while next < spans.Count && spans.[next].SpanStart <= span.SpanStop do
            span.SpanStop <- max span.SpanStop spans.[next].SpanStop
            next <- next + 1
        // Close the gap in one pass, then drop the tail.
        let absorbed = next - slot - 1
        if absorbed > 0 then
            for i = next to spans.Count - 1 do spans.[i - absorbed] <- spans.[i]
            for i = 1 to absorbed do spans.RemoveAt (spans.Count - 1)

let private clipSpans (spans: ResizeArray<DraftSpan>) (size: int64) : unit =
    while spans.Count > 0 && spans.[spans.Count - 1].SpanStart >= size do
        spans.RemoveAt (spans.Count - 1)
    if spans.Count > 0 then
        let last = spans.[spans.Count - 1]
        if last.SpanStop > size then last.SpanStop <- size

/// Whether any staged byte lies in [offset, stop).
let private touchesStaged (state: DraftState) (offset: int64) (stop: int64) : bool =
    if offset >= stop then false
    else
        let slot = spanSlot state.Spans (offset + 1L)
        slot < state.Spans.Count && state.Spans.[slot].SpanStart < stop

/// Whether [offset, stop) needs no original bytes: the part of it inside the
/// kept prefix is all staged. Spans never touch, so one span must cover that part.
let private withoutOriginal (state: DraftState) (offset: int64) (stop: int64) : bool =
    let keptStop = min stop state.KeptLength
    if offset >= keptStop then true
    else
        let slot = spanSlot state.Spans (offset + 1L)
        slot < state.Spans.Count
        && state.Spans.[slot].SpanStart <= offset
        && state.Spans.[slot].SpanStop >= keptStop

/// Copy staged bytes over a window that starts at `offset`. Every page beneath a
/// span exists, so this replaces whatever the window held there.
let private overlayStaged (state: DraftState) (offset: int64) (window: byte[]) : unit =
    let stop = offset + int64 window.Length
    let mutable i = spanSlot state.Spans offset
    while i < state.Spans.Count && state.Spans.[i].SpanStart < stop do
        let from = max offset state.Spans.[i].SpanStart
        let upto = min stop state.Spans.[i].SpanStop
        if upto > from then
            memReadInto state.Staged from window (int (from - offset)) (int (upto - from))
        i <- i + 1

let private stagedRanges (state: DraftState) : DraftRange[] =
    let ranges = ResizeArray<DraftRange>()
    for i = 0 to state.Spans.Count - 1 do
        let stop = state.Spans.[i].SpanStop
        let mutable pos = state.Spans.[i].SpanStart
        while pos < stop do
            let count = int (min (int64 maxDraftRange) (stop - pos))
            let range : DraftRange = { Offset = pos; Bytes = memReadSlice state.Staged pos count }
            ranges.Add range
            pos <- pos + int64 count
    ranges.ToArray()

let private releaseStaged (state: DraftState) : unit =
    state.Staged <- memEmpty ()
    state.Spans <- ResizeArray<DraftSpan>()

/// Run one operation at a time: a provider callback that re-enters the draft
/// gets Conflict. Staged data is dropped as soon as the draft is finished.
let private exclusive (state: DraftState) (action: unit -> ScopeResult<'T>) : ScopeResult<'T> =
    if state.Busy then Err Conflict
    else
        match cellStatus state.DraftCell state.DraftBinding with
        | Err e ->
            releaseStaged state
            Err e
        | Ok () ->
            state.Busy <- true
            let result = action ()
            state.Busy <- false
            if state.DraftCell.CellLost || not state.DraftCell.CellOpen then releaseStaged state
            result

/// Start a draft beneath `above`. `expected` is the revision a commit replaces,
/// or None to create. `place` finds the current paths of the file or save slot.
let private startDraft
    (bound: Binding)
    (above: HandleCell)
    (expected: DocumentStamp option)
    (isSave: bool)
    (place: unit -> ScopeResult<string[][]>)
    (published: DocumentStamp -> unit)
    : ScopeResult<Draft> =
    let cell = newCell (Some above)
    match leafHooks bound (fun () -> cellLive cell bound) with
    | Err e -> Err e
    | Ok hooks ->
        let replacedLength = match expected with Some stamp -> stamp.Length | None -> 0L
        let newEntries = if expected.IsSome then 0 else 1
        let kept = if isSave then 0L else replacedLength
        let state : DraftState =
            { DraftCell = cell
              DraftBinding = bound
              KeptLength = kept
              DraftLength = kept
              Staged = memEmpty ()
              Spans = ResizeArray<DraftSpan>()
              Busy = false
              Conflicted = false }

        let writablePlaces () : ScopeResult<string[][]> =
            match cellStatus cell bound with
            | Err e -> Err e
            | Ok () ->
                match place () with
                | Err e -> Err e
                | Ok places ->
                    match checkWrites bound places with
                    | Err e -> Err e
                    | Ok () ->
                        match cellStatus cell bound with
                        | Err e -> Err e
                        | Ok () -> Ok places

        // Quotas first: measuring them calls the stores, so authority goes last.
        let admit (size: int64) : ScopeResult<string[][]> =
            match checkQuotas bound (size - replacedLength) newEntries with
            | Err e -> Err e
            | Ok () -> writablePlaces ()

        let size () : ScopeResult<int64> =
            match cellStatus cell bound with
            | Err e -> Err e
            | Ok () -> Ok state.DraftLength

        let read (offset: int64) (len: int) : ScopeResult<byte[]> =
            if offset < 0L || len < 0 then Err InvalidRange
            else
                exclusive state (fun () ->
                    let at = min offset state.DraftLength
                    let want = min (int64 len) (state.DraftLength - at)
                    if want > int64 memMaxArray then Err BackendError
                    elif state.Conflicted then
                        // The original is stale: serve staged bytes and holes only,
                        // without asking the provider.
                        if not (withoutOriginal state at (at + want)) then Err Changed
                        else
                            let window = Array.zeroCreate<byte> (int want)
                            overlayStaged state at window
                            Ok window
                    else
                        // Before a commit has conflicted, a stale draft fails even
                        // where the window is all staged.
                        let original : ScopeResult<byte[]> =
                            match expected with
                            | Some stamp when not isSave ->
                                let from = min at state.KeptLength
                                match place () with
                                | Err e -> Err e
                                | Ok places ->
                                    readPinned hooks (leafOf places) stamp from (min want (state.KeptLength - from))
                            | _ -> Ok [||]
                        match original with
                        | Err e -> Err e
                        | Ok prefix ->
                            match cellStatus cell bound with
                            | Err e -> Err e
                            // Pass a complete original through, as readDocument does.
                            // The provider may still own it, so never overlay it.
                            | Ok () when int64 prefix.Length = want && not (touchesStaged state at (at + want)) ->
                                Ok prefix
                            | Ok () ->
                                let window = Array.zeroCreate<byte> (int want)
                                Array.blit prefix 0 window 0 prefix.Length
                                overlayStaged state at window
                                Ok window)

        let write (offset: int64) (data: byte[]) : ScopeResult<unit> =
            if offset < 0L || offset > 0x7FFFFFFFFFFFFFFFL - int64 data.Length then Err InvalidRange
            else
                exclusive state (fun () ->
                    let stop = offset + int64 data.Length
                    let grows = data.Length > 0 && stop > state.DraftLength
                    let admitted : ScopeResult<string[][]> =
                        if state.Conflicted then Err Conflict
                        elif grows then admit stop
                        else writablePlaces ()
                    match admitted with
                    | Err e -> Err e
                    | Ok _ ->
                        if data.Length > 0 then
                            memWriteSlice state.Staged offset data
                            coverSpan state.Spans offset stop
                            if grows then state.DraftLength <- stop
                        Ok ())

        let truncate (newSize: int64) : ScopeResult<unit> =
            if newSize < 0L then Err InvalidRange
            else
                exclusive state (fun () ->
                    let admitted : ScopeResult<string[][]> =
                        if state.Conflicted then Err Conflict
                        elif newSize > state.DraftLength then admit newSize
                        else writablePlaces ()
                    match admitted with
                    | Err e -> Err e
                    | Ok _ ->
                        // Cut bytes never return: growing again reads zeros.
                        state.KeptLength <- min state.KeptLength newSize
                        clipSpans state.Spans newSize
                        if newSize < state.Staged.ByteLength then memResize state.Staged newSize
                        state.DraftLength <- newSize
                        Ok ())

        let abort () : unit =
            cell.CellOpen <- false
            // An operation in flight sees the closed cell and releases the data.
            if not state.Busy then releaseStaged state

        let publish (places: string[][]) : ScopeResult<unit> =
            let patch : DraftPatch =
                { BaseLength = state.KeptLength
                  FinalLength = state.DraftLength
                  Ranges = stagedRanges state
                  IsSave = isSave }
            let authorize () : ScopeResult<unit> =
                match admit patch.FinalLength with
                | Err e -> Err e
                | Ok now -> if samePlaces now places then Ok () else Err Conflict
            match hooks.Publish (leafOf places) expected patch authorize with
            | Err Uncertain -> Err Uncertain
            | Err e ->
                // Definitely not published, so lost authority is the better answer.
                match cellStatus cell bound with
                | Err lost -> Err lost
                | Ok () -> Err e
            | Ok stamp ->
                match cellStatus cell bound with
                | Err _ -> Err Uncertain
                | Ok () ->
                    if stamp.Length <> patch.FinalLength then Err Uncertain
                    else
                        published stamp
                        Ok ()

        let commit () : ScopeResult<unit> =
            exclusive state (fun () ->
                if state.Conflicted then Err Conflict
                else
                    let attempt : ScopeResult<unit> =
                        match admit state.DraftLength with
                        | Err e -> Err e
                        | Ok places -> publish places
                    let outcome : ScopeResult<unit> =
                        match attempt with
                        | Err Changed -> Err Conflict
                        | Err AlreadyExists -> Err Conflict
                        | Err NotFound when expected.IsSome -> Err Conflict
                        | other -> other
                    match outcome with
                    | Err Conflict when not isSave ->
                        // Nothing was published. Keep the staged bytes readable,
                        // unless a callback closed the draft or lost its authority.
                        match cellStatus cell bound with
                        | Err lost -> Err lost
                        | Ok () ->
                            state.Conflicted <- true
                            outcome
                    | _ ->
                        // A document draft survives a definite refusal such as a
                        // full quota. A save target gets exactly one attempt.
                        let finished =
                            match outcome with
                            | Ok () | Err Uncertain -> true
                            | Err _ -> isSave
                        if finished then cell.CellOpen <- false
                        outcome)

        match writablePlaces () with
        | Err e -> Err e
        | Ok _ -> Ok (proxyDraft size read write truncate abort commit)

let draftSize (draft: Draft) : ScopeResult<int64> = draft.DraftSizeFn ()

/// Read a window of the draft, clamped to its size. Changed if the revision the
/// draft was started from is no longer current. After a document commit returned
/// Conflict, windows made only of staged bytes and zero-fill can still be read;
/// any window that needs original bytes is Changed.
let readDraft (draft: Draft) (offset: int64) (len: int) : ScopeResult<byte[]> = draft.DraftReadFn offset len

/// Stage bytes at any offset. A gap past the end reads as zeros and is charged
/// against quotas like written bytes.
let writeDraft (draft: Draft) (offset: int64) (data: byte[]) : ScopeResult<unit> = draft.DraftWriteFn offset data
let truncateDraft (draft: Draft) (newSize: int64) : ScopeResult<unit> = draft.DraftTruncateFn newSize
let abortDraft (draft: Draft) : unit = draft.DraftAbortFn ()

/// Publish the draft. Success, Conflict and Uncertain are final.
///
/// A document edit atomically replaces the revision it started from. Conflict
/// means nothing was published: the draft refuses writes and further commits,
/// but keeps its size and staged bytes readable until it is aborted. Other
/// definite refusals, such as a full quota, leave it open for another attempt.
///
/// A save target's draft gets one attempt and is closed by any outcome. A
/// CreateOnly save is an exclusive create that never replaces a file.
///
/// Uncertain means the change may or may not have been published; an exclusive
/// create can end this way with the new file present. Nothing stays readable.
let commitDraft (draft: Draft) : ScopeResult<unit> = draft.DraftCommitFn ()

// ---- Documents -------------------------------------------------------------

type private DocumentState = { mutable Pinned: DocumentStamp }

let rec private mintDocument
    (bound: Binding)
    (cell: HandleCell)
    (hooks: DocumentHooks)
    (holder: int64)
    (rights: Rights)
    (stamp: DocumentStamp)
    : Document =
    let state : DocumentState = { Pinned = stamp }

    let read (offset: int64) (len: int) : ScopeResult<byte[]> =
        if offset < 0L || len < 0 then Err InvalidRange
        else
            match cellStatus cell bound with
            | Err e -> Err e
            | Ok () ->
                let pinned = state.Pinned
                match currentPlaces bound pinned with
                | Err e -> Err e
                | Ok places ->
                    let at = min offset pinned.Length
                    match readPinned hooks (leafOf places) pinned at (min (int64 len) (pinned.Length - at)) with
                    | Err e -> Err e
                    | Ok data ->
                        match cellStatus cell bound with
                        | Err e -> Err e
                        | Ok () -> Ok data

    let size () : ScopeResult<int64> =
        let pinned = state.Pinned
        match read 0L 0 with
        | Err e -> Err e
        | Ok _ -> Ok pinned.Length

    let beginEdit () : ScopeResult<Draft> =
        match cellStatus cell bound with
        | Err e -> Err e
        | Ok () ->
            if rights <> ReadWrite then Err Denied
            else
                let pinned = state.Pinned
                match read 0L 0 with
                | Err e -> Err e
                | Ok _ ->
                    startDraft bound cell (Some pinned) false
                        (fun () -> currentPlaces bound pinned)
                        (fun next -> state.Pinned <- next)

    // The delegate starts at this revision and never follows this document.
    let delegateTo (childHolder: int64) (childRights: Rights) : ScopeResult<Document> =
        match cellStatus cell bound with
        | Err e -> Err e
        | Ok () ->
            if childRights = ReadWrite && rights <> ReadWrite then Err Denied
            else
                let child = newCell (Some cell)
                match leafHooks bound (fun () -> cellLive child bound) with
                | Err e -> Err e
                | Ok childHooks -> Ok (mintDocument bound child childHooks childHolder childRights state.Pinned)

    proxyDocument holder rights size read beginEdit delegateTo (fun () -> cell.CellOpen <- false)

/// Open one existing file, pinned at its current revision. The document follows
/// the file through renames that stay within the grant.
let openDocument (grant: Grant) (holder: int64) (path: string) (rights: Rights) : ScopeResult<Document> =
    match bindFile grant path with
    | Err e -> Err e
    | Ok bound ->
        let cell = newCell None
        let checkRights (places: string[][]) : ScopeResult<unit> =
            if rights = ReadWrite then checkWrites bound places else Ok ()
        match checkRights bound.Places with
        | Err e -> Err e
        | Ok () ->
            match leafHooks bound (fun () -> cellLive cell bound) with
            | Err e -> Err e
            | Ok hooks ->
                let leaf = leafOf bound.Places
                let caps = hooks.Capabilities leaf
                if not caps.ReadDocument || (rights = ReadWrite && not caps.EditDocument) then Err Unsupported
                else
                    match probeFile hooks leaf with
                    | Err e -> Err e
                    | Ok stamp ->
                        match currentPlaces bound stamp with
                        | Err e -> Err e
                        | Ok places ->
                            match checkRights places with
                            | Err e -> Err e
                            | Ok () ->
                                match cellStatus cell bound with
                                | Err e -> Err e
                                | Ok () -> Ok (mintDocument bound cell hooks holder rights stamp)

/// Size of the pinned revision; Changed if that revision is no longer current.
let documentSize (document: Document) : ScopeResult<int64> = document.DocumentSizeFn ()
let documentHolder (document: Document) : int64 = document.DocumentHolderId
let documentRights (document: Document) : Rights = document.DocumentAccess

/// Read a window of the pinned revision, clamped to its size.
let readDocument (document: Document) (offset: int64) (len: int) : ScopeResult<byte[]> =
    document.DocumentReadFn offset len

/// Derive a document for another holder with the same or fewer rights. It dies
/// with this one but stays at the revision this one has now.
let delegateDocument (document: Document) (holder: int64) (rights: Rights) : ScopeResult<Document> =
    document.DocumentDelegateFn holder rights

let closeDocument (document: Document) : unit = document.DocumentCloseFn ()

/// Start an edit of the pinned revision. A successful commit advances this
/// document only; other documents and drafts keep the revision they had.
let beginDraft (document: Document) : ScopeResult<Draft> = document.DocumentEditFn ()

// ---- Save targets ----------------------------------------------------------

type private TargetState = { mutable Started: bool }

/// Approve one save to exactly this name. ReplaceExisting needs an existing file
/// and replaces only the revision found now. Contents are never readable here.
let openSaveTarget (grant: Grant) (holder: int64) (path: string) (mode: SaveMode) : ScopeResult<SaveTarget> =
    match bindFile grant path with
    | Err e -> Err e
    | Ok bound ->
        let cell = newCell None
        let leaf = leafOf bound.Places

        let mint (expected: DocumentStamp option) (anchor: unit -> bool) : SaveTarget =
            let state : TargetState = { Started = false }
            // The slot is fixed: it must still be reached by the approved path.
            let place () : ScopeResult<string[][]> =
                if not (anchor ()) then Err Changed
                else
                    match placesOf false bound leaf with
                    | Err e -> Err e
                    | Ok places -> if samePlaces places bound.Places then Ok places else Err Changed
            let beginOnce () : ScopeResult<Draft> =
                match cellStatus cell bound with
                | Err e -> Err e
                | Ok () ->
                    if state.Started then Err Closed
                    else
                        state.Started <- true
                        match startDraft bound cell expected true place (fun _ -> cell.CellOpen <- false) with
                        | Ok draft -> Ok draft
                        | Err e ->
                            state.Started <- false
                            Err e
            proxySaveTarget holder beginOnce (fun () -> cell.CellOpen <- false)

        match checkWrites bound bound.Places with
        | Err e -> Err e
        | Ok () ->
            match leafHooks bound (fun () -> cellLive cell bound) with
            | Err e -> Err e
            | Ok hooks ->
                let caps = hooks.Capabilities leaf
                let offered =
                    match mode with
                    | CreateOnly -> caps.CreateTarget
                    | ReplaceExisting -> caps.ReplaceTarget
                if not offered then Err Unsupported
                else
                    // Pin the parent before looking at the slot inside it.
                    let anchored : ScopeResult<unit -> bool> =
                        match (leafProvider bound).AnchorFn with
                        | None -> Err Unsupported
                        | Some capture -> capture (Array.sub leaf 0 (leaf.Length - 1))
                    match anchored with
                    | Err e -> Err e
                    | Ok anchor ->
                        // Creation is decided at commit. A probe, where there is
                        // one, only reports an existing file early.
                        let expected : ScopeResult<DocumentStamp option> =
                            match mode with
                            | CreateOnly ->
                                match probeFile hooks leaf with
                                | Ok _ -> Err AlreadyExists
                                | Err NotFound -> Ok None
                                | Err Unsupported -> Ok None
                                | Err e -> Err e
                            | ReplaceExisting ->
                                match probeFile hooks leaf with
                                | Ok stamp -> Ok (Some stamp)
                                | Err e -> Err e
                        match expected with
                        | Err e -> Err e
                        | Ok stamp ->
                            match checkWrites bound bound.Places with
                            | Err e -> Err e
                            | Ok () ->
                                match cellStatus cell bound with
                                | Err e -> Err e
                                | Ok () -> Ok (mint stamp anchor)

let saveTargetHolder (target: SaveTarget) : int64 = target.TargetHolderId

/// Closing a target also invalidates the draft it issued.
let closeSaveTarget (target: SaveTarget) : unit = target.TargetCloseFn ()

/// Start the target's only draft, which is empty. Closed on a second call.
let beginSave (target: SaveTarget) : ScopeResult<Draft> = target.TargetBeginFn ()

// ---- Open files ------------------------------------------------------------

type private LiveState = {
    LiveCell: HandleCell
    LiveBinding: Binding
    LiveObject: LiveFile
    mutable LiveCalls: int
    mutable LiveReleased: bool
}

/// Release the provider's object once, and never beneath a running call.
let private releaseLive (state: LiveState) : unit =
    if state.LiveCalls = 0 && not state.LiveReleased then
        state.LiveReleased <- true
        state.LiveObject.Release ()

let private withLive (state: LiveState) (action: LiveFile -> ScopeResult<'T>) : ScopeResult<'T> =
    match cellStatus state.LiveCell state.LiveBinding with
    | Err e ->
        releaseLive state
        Err e
    | Ok () ->
        state.LiveCalls <- state.LiveCalls + 1
        let result = action state.LiveObject
        state.LiveCalls <- state.LiveCalls - 1
        match cellStatus state.LiveCell state.LiveBinding with
        | Err e ->
            releaseLive state
            Err e
        | Ok () -> result

/// Open the live object at `path`, read-only. Later in-place changes are visible.
let openFile (grant: Grant) (holder: int64) (path: string) : ScopeResult<OpenFile> =
    match bindFile grant path with
    | Err e -> Err e
    | Ok bound ->
        let cell = newCell None
        match leafHooks bound (fun () -> cellLive cell bound) with
        | Err e -> Err e
        | Ok hooks ->
            let leaf = leafOf bound.Places
            let caps = hooks.Capabilities leaf
            if not caps.OpenFile then Err Unsupported
            else
                match hooks.OpenLive leaf with
                | Err e -> Err e
                | Ok live ->
                    let state : LiveState =
                        { LiveCell = cell
                          LiveBinding = bound
                          LiveObject = live
                          LiveCalls = 0
                          LiveReleased = false }
                    let size () : ScopeResult<int64> =
                        withLive state (fun file ->
                            match file.SizeNow () with
                            | Ok n when n < 0L -> Err BackendError
                            | result -> result)
                    let read (offset: int64) (len: int) : ScopeResult<byte[]> =
                        if offset < 0L || len < 0 then Err InvalidRange
                        else
                            withLive state (fun file ->
                                match file.ReadAt offset len with
                                | Ok data when data.Length > len -> Err BackendError
                                | result -> result)
                    let close () : unit =
                        cell.CellOpen <- false
                        releaseLive state
                    match cellStatus cell bound with
                    | Err e ->
                        releaseLive state
                        Err e
                    | Ok () -> Ok (proxyOpenFile holder size read close)

let openFileHolder (file: OpenFile) : int64 = file.FileHolderId

/// Read from the live object. The result may be shorter than requested.
let readOpenFile (file: OpenFile) (offset: int64) (len: int) : ScopeResult<byte[]> = file.FileReadFn offset len
let openFileSize (file: OpenFile) : ScopeResult<int64> = file.FileSizeFn ()
let closeOpenFile (file: OpenFile) : unit = file.FileCloseFn ()

// ---- Imported blobs --------------------------------------------------------

type private BlobState = { mutable BlobBytes: byte[] }

/// Copy at most `maxBytes` of a file into local memory. A larger file fails; it
/// is never cut short.
let importBlob (grant: Grant) (holder: int64) (path: string) (maxBytes: int) : ScopeResult<FixedBlob> =
    if maxBytes < 0 then Err InvalidRange
    else
        match bindFile grant path with
        | Err e -> Err e
        | Ok bound ->
            let cell = newCell None
            match leafHooks bound (fun () -> cellLive cell bound) with
            | Err e -> Err e
            | Ok hooks ->
                let leaf = leafOf bound.Places
                let caps = hooks.Capabilities leaf
                if not caps.ImportBlob then Err Unsupported
                else
                    match hooks.Import leaf maxBytes with
                    | Err e -> Err e
                    | Ok data ->
                        match cellStatus cell bound with
                        | Err e -> Err e
                        | Ok () ->
                            if data.Length > maxBytes then Err BackendError
                            else
                                let state : BlobState = { BlobBytes = data }
                                let size () : ScopeResult<int64> =
                                    match cellStatus cell bound with
                                    | Err e -> Err e
                                    | Ok () -> Ok (int64 state.BlobBytes.Length)
                                let read (offset: int64) (len: int) : ScopeResult<byte[]> =
                                    if offset < 0L || len < 0 then Err InvalidRange
                                    else
                                        match cellStatus cell bound with
                                        | Err e -> Err e
                                        | Ok () ->
                                            let bytes = state.BlobBytes
                                            let at = int (min offset (int64 bytes.Length))
                                            Ok (Array.sub bytes at (min len (bytes.Length - at)))
                                let close () : unit =
                                    cell.CellOpen <- false
                                    state.BlobBytes <- [||]
                                Ok (proxyBlob holder size read close)

let blobHolder (blob: FixedBlob) : int64 = blob.BlobHolderId
let readBlob (blob: FixedBlob) (offset: int64) (len: int) : ScopeResult<byte[]> = blob.BlobReadFn offset len
let blobSize (blob: FixedBlob) : ScopeResult<int64> = blob.BlobSizeFn ()
let closeBlob (blob: FixedBlob) : unit = blob.BlobCloseFn ()

// ---- Location queries ------------------------------------------------------

/// What this grant can do at `path` ("" is the grant root): the provider's
/// features, less those that need write authority the grant lacks, and less save
/// targets where directories cannot be pinned. Says nothing about existence or
/// quotas.
let documentCapabilities (grant: Grant) (path: string) : ScopeResult<DocumentCapabilities> =
    match bindPath true (fun _ -> false) grant path with
    | Err e -> Err e
    | Ok bound ->
        match leafHooks bound (fun () -> bindingLive bound) with
        | Err Unsupported -> Ok noDocumentCapabilities
        | Err e -> Err e
        | Ok hooks ->
            let offered = hooks.Capabilities (leafOf bound.Places)
            let caps =
                if (leafProvider bound).AnchorFn.IsSome then offered
                else { offered with CreateTarget = false; ReplaceTarget = false }
            match checkWrites bound bound.Places with
            | Ok () -> Ok caps
            | Err Denied ->
                if bindingLive bound then
                    Ok { caps with EditDocument = false; CreateTarget = false; ReplaceTarget = false }
                else Err Revoked
            | Err e -> Err e

/// Pin the directory at `path` ("" is the grant root). The result holds while
/// the grant is live and the same directory is still reached by the same route.
let captureDirectory (grant: Grant) (path: string) : ScopeResult<unit -> bool> =
    match bindPath true (fun provider -> provider.AnchorFn.IsSome) grant path with
    | Err e -> Err e
    | Ok bound ->
        match (leafProvider bound).AnchorFn with
        | None -> Err Unsupported
        | Some capture ->
            let leaf = leafOf bound.Places
            match capture leaf with
            | Err e -> Err e
            | Ok anchor ->
                let standing () : bool =
                    bindingLive bound
                    && anchor ()
                    // Only a mount can remap the path; bindPath checked the rest.
                    && (bound.Mounts.Length = 0
                        || (match placesOf true bound leaf with
                            | Ok places -> samePlaces places bound.Places
                            | Err _ -> false))
                if standing () then Ok standing
                elif bindingLive bound then Err Changed
                else Err Revoked

/// Whether policy lets the folder at `path` ("" is the grant root) be delegated,
/// at this provider and at every mount source behind the path.
let canGrantFolder (grant: Grant) (path: string) : bool =
    match validatePath true path with
    | Err _ -> false
    | Ok rel ->
        let mutable source = grant
        let mutable place = concatSegments grant.Lease.Root rel
        let mutable layers = 1
        let mutable allowed = checkLive grant
        let mutable walking = true
        while allowed && walking do
            let provider : Provider = source.Scope
            if not (provider.MayGrantFolder place) then allowed <- false
            else
                match provider.Documents with
                | MountDocuments find ->
                    match find place with
                    // A mount point or its ancestor has no single source, and some
                    // mounts route no documents. The mount's own folder policy, just
                    // asked, answers for what lies behind it.
                    | Err IsDirectory | Err Unsupported -> walking <- false
                    | Err _ -> allowed <- false
                    | Ok mount ->
                        match validatePath true mount.RelativePath with
                        | Err _ -> allowed <- false
                        | Ok inner ->
                            if layers >= maxDocumentLayers || not (checkLive mount.Source) || not (mount.IsLive ()) then
                                allowed <- false
                            else
                                source <- mount.Source
                                place <- concatSegments mount.Source.Lease.Root inner
                                layers <- layers + 1
                | _ -> walking <- false
        allowed && checkLive grant

/// Delegate one explicitly approved folder ("" is the grant root) to `holder`,
/// read-only and with the parent's quotas. Unlike narrow, the grant is bound to
/// the directory that is there now: it and everything derived from it are
/// revoked for good once that directory is found removed, replaced or no longer
/// reached by the same route. Unsupported where directories cannot be pinned.
let narrowFolder (parent: Grant) (holder: int64) (path: string) : ScopeResult<Grant> =
    if not (checkLive parent) then Err Revoked
    else
        match validatePath true path with
        | Err e -> Err e
        | Ok _ ->
            if not (canGrantFolder parent path) then
                if checkLive parent then Err Denied else Err Revoked
            else
                match captureDirectory parent path with
                | Err e -> Err e
                | Ok standing ->
                    match narrow parent holder path ReadOnly parent.Lease.ByteQuota parent.Lease.EntryQuota with
                    | Err e -> Err e
                    | Ok narrowed ->
                        let lease = narrowed.Lease
                        // One failure ends the lease, so nothing can revive it.
                        let live () : bool =
                            if not lease.Active then false
                            elif standing () then true
                            else
                                lease.Active <- false
                                false
                        // `standing` already checks the parent grant and its provider,
                        // so withLiveness would only ask their callbacks twice.
                        let provider = parent.Scope
                        let anchored : Provider = { provider with LiveFn = Some live }
                        let folder : Grant = { narrowed with Scope = anchored }
                        // Policy may have changed, or the folder been replaced, since
                        // the first check. Liveness goes last, after every callback.
                        let allowed = canGrantFolder parent path
                        if not (checkLive folder) then Err Revoked
                        elif not allowed then Err Denied
                        else Ok folder

type private MemClock = { mutable Tick: int64 }

type private MemCore = {
    CoreStore: BackingStore
    CoreMove: bool -> string[] -> string[] -> ScopeResult<unit>
    CoreTruncate: string[] -> int64 -> ScopeResult<unit>
    CoreReadRange: string[] -> int64 -> int -> ScopeResult<byte[]>
    CoreWriteRange: string[] -> int64 -> byte[] -> ScopeResult<int>
    CoreDocuments: DocumentHooks
    CoreAnchor: string[] -> ScopeResult<unit -> bool>
}

/// Pure in-memory BackingStore paired with its atomic file rename, truncate,
/// range-read/write and document hooks (matching transactional JFS semantics;
/// zero ambient filesystem; safe in both host FSI and rbtc kernel builds).
let private memStoreCore () : MemCore =
    let dirs = ResizeArray<string>()
    let dirIds = ResizeArray<int64>()
    let filePaths = ResizeArray<string>()
    let fileData = ResizeArray<MemData>()
    let clock : MemClock = { Tick = 0L }
    dirs.Add ""
    dirIds.Add 0L

    // Every change takes a fresh tick, so an object or directory is unchanged
    // since a probe exactly when its ticks are no later than the probe's.
    let nextTick () : int64 =
        clock.Tick <- clock.Tick + 1L
        clock.Tick

    let enroll (file: MemData) : unit =
        let now = nextTick ()
        file.ObjectId <- now
        file.ObjectTick <- now
        file.PlaceTick <- now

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
                let file = memFromBytes data
                enroll file
                if fi >= 0 then
                    fileData.[fi] <- file
                else
                    filePaths.Add key
                    fileData.Add file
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
                        dirIds.RemoveAt di
                        Ok ()

    let mkdirPath (segs: string[]) : ScopeResult<unit> =
        if segs.Length = 0 then Err AlreadyExists
        else
            let key = joinPath segs
            if findDir key >= 0 || findFile key >= 0 then Err AlreadyExists
            elif findDir (parentKey segs) < 0 then Err NotFound
            else
                dirs.Add key
                dirIds.Add (nextTick ())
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
                        fileData.[fi].PlaceTick <- nextTick ()
                        Ok ()
                    elif not replace then Err AlreadyExists
                    elif di = fi then Ok ()
                    else
                        fileData.[fi].PlaceTick <- nextTick ()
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
                    fileData.[fi].ObjectTick <- nextTick ()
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
                    if data.Length > 0 then fileData.[fi].ObjectTick <- nextTick ()
                    Ok data.Length

    let splitPath (key: string) : string[] =
        let parts = ResizeArray<string>()
        let mutable start = 0
        for i = 0 to key.Length - 1 do
            if key.[i] = '/' then
                parts.Add (key.Substring(start, i - start))
                start <- i + 1
        parts.Add (key.Substring(start, key.Length - start))
        parts.ToArray()

    let findRegular (segs: string[]) : ScopeResult<int> =
        let key = joinPath segs
        if findDir key >= 0 then Err IsDirectory
        else
            let fi = findFile key
            if fi < 0 then Err NotFound else Ok fi

    let locateObject (id: int64) : ScopeResult<string[]> =
        let mutable found = -1
        let mutable i = 0
        while found < 0 && i < fileData.Count do
            if fileData.[i].ObjectId = id then found <- i
            i <- i + 1
        if found < 0 then Err Changed else Ok (splitPath filePaths.[found])

    // A stamp's Revision is the store's tick when it was taken; its Slot is the
    // tick at which the object was last placed at its path.
    let stampOf (file: MemData) : DocumentStamp =
        let id = file.ObjectId
        { Revision = clock.Tick
          Slot = file.PlaceTick
          Length = file.ByteLength
          Resolve = (fun () -> locateObject id) }

    /// The stamped object, only if it is unchanged and at exactly this path.
    let findStamped (segs: string[]) (stamp: DocumentStamp) : ScopeResult<int> =
        match findRegular segs with
        | Err _ -> Err Changed
        | Ok fi ->
            if fileData.[fi].ObjectTick > stamp.Revision then Err Changed
            else
                match stamp.Resolve () with
                | Ok now when samePath now segs -> Ok fi
                | _ -> Err Changed

    let readRevision (segs: string[]) (stamp: DocumentStamp) (offset: int64) (len: int) : ScopeResult<byte[]> =
        match findStamped segs stamp with
        | Err e -> Err e
        | Ok fi ->
            let file = fileData.[fi]
            if offset < 0L || len < 0 || offset > file.ByteLength || int64 len > file.ByteLength - offset then
                Err InvalidRange
            else Ok (memReadSlice file offset len)

    let validPatch (patch: DraftPatch) (available: int64) : bool =
        let mutable ok =
            patch.BaseLength >= 0L && patch.BaseLength <= available && patch.BaseLength <= patch.FinalLength
        for i = 0 to patch.Ranges.Length - 1 do
            let range = patch.Ranges.[i]
            if range.Offset < 0L || range.Offset > patch.FinalLength - int64 range.Bytes.Length then ok <- false
        ok

    let applyPatch (file: MemData) (patch: DraftPatch) : unit =
        memResize file patch.BaseLength
        memResize file patch.FinalLength
        for i = 0 to patch.Ranges.Length - 1 do
            memWriteSlice file patch.Ranges.[i].Offset patch.Ranges.[i].Bytes

    let publish
        (segs: string[])
        (expected: DocumentStamp option)
        (patch: DraftPatch)
        (authorize: unit -> ScopeResult<unit>)
        : ScopeResult<DocumentStamp> =
        if segs.Length = 0 then Err IsDirectory
        else
            match authorize () with
            | Err e -> Err e
            | Ok () ->
                // Nothing below leaves this store, so check and change are one step.
                match expected with
                | None ->
                    let key = joinPath segs
                    if findDir key >= 0 || findFile key >= 0 then Err Conflict
                    elif findDir (parentKey segs) < 0 then Err NotFound
                    elif not (validPatch patch 0L) then Err BackendError
                    else
                        let file = memEmpty ()
                        applyPatch file patch
                        enroll file
                        filePaths.Add key
                        fileData.Add file
                        Ok (stampOf file)
                | Some stamp ->
                    match findStamped segs stamp with
                    | Err _ -> Err Conflict
                    | Ok fi ->
                        let old = fileData.[fi]
                        // A save names a slot, so moving the file away and back counts.
                        // findStamped has already checked the revision.
                        if patch.IsSave && old.PlaceTick <> stamp.Slot then Err Conflict
                        elif not (validPatch patch (if patch.IsSave then 0L else old.ByteLength)) then Err BackendError
                        elif patch.IsSave then
                            let file = memEmpty ()
                            applyPatch file patch
                            enroll file
                            fileData.[fi] <- file
                            Ok (stampOf file)
                        else
                            applyPatch old patch
                            old.ObjectTick <- nextTick ()
                            Ok (stampOf old)

    // Holds the object itself: it follows renames and in-place writes, and
    // survives deletion or replacement of its path.
    let openLive (segs: string[]) : ScopeResult<LiveFile> =
        match findRegular segs with
        | Err e -> Err e
        | Ok fi ->
            let file = fileData.[fi]
            let readAt (offset: int64) (len: int) : ScopeResult<byte[]> =
                if offset < 0L || len < 0 then Err InvalidRange
                else
                    let at = min offset file.ByteLength
                    let take = min (int64 len) (file.ByteLength - at)
                    Ok (memReadSlice file at (int (min take (int64 memMaxArray))))
            Ok { SizeNow = (fun () -> Ok file.ByteLength)
                 ReadAt = readAt
                 Release = (fun () -> ()) }

    let importFile (segs: string[]) (maxBytes: int) : ScopeResult<byte[]> =
        match findRegular segs with
        | Err e -> Err e
        | Ok fi ->
            let file = fileData.[fi]
            if file.ByteLength > int64 maxBytes then Err QuotaExceeded
            elif file.ByteLength > int64 memMaxArray then Err BackendError
            else Ok (memReadSlice file 0L (int file.ByteLength))

    let probe (segs: string[]) : ScopeResult<DocumentStamp> =
        match findRegular segs with
        | Err e -> Err e
        | Ok fi -> Ok (stampOf fileData.[fi])

    let allCapabilities : DocumentCapabilities =
        { OpenFile = true
          ImportBlob = true
          ReadDocument = true
          EditDocument = true
          CreateTarget = true
          ReplaceTarget = true }

    let documents : DocumentHooks =
        { Capabilities = (fun _ -> allCapabilities)
          Probe = probe
          ReadRevision = readRevision
          Publish = publish
          OpenLive = openLive
          Import = importFile }

    // Only empty directories can be removed, so ancestors need no check.
    let anchor (segs: string[]) : ScopeResult<unit -> bool> =
        let key = joinPath segs
        let di = findDir key
        if di < 0 then
            if findFile key >= 0 then Err NotDirectory else Err NotFound
        else
            let id = dirIds.[di]
            Ok (fun () ->
                let now = findDir key
                now >= 0 && dirIds.[now] = id)

    let store : BackingStore =
        { Stat = statPath
          List = listPath
          ReadFile = readPath
          WriteFile = writePath
          Delete = deletePath
          Mkdir = mkdirPath }
    { CoreStore = store
      CoreMove = renamePath
      CoreTruncate = truncatePath
      CoreReadRange = readRangePath
      CoreWriteRange = writeRangePath
      CoreDocuments = documents
      CoreAnchor = anchor }

let memStoreWithHooks () =
    let core = memStoreCore ()
    struct (core.CoreStore, core.CoreMove false, core.CoreTruncate, core.CoreReadRange)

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

/// Create an isolated Provider over a fresh in-memory store with rename, truncate,
/// range-read/write, document and directory-anchor hooks.
let createMemProvider () : Provider =
    let core = memStoreCore ()
    let hooks = core.CoreDocuments
    let provider = createProviderWithHooks core.CoreStore (core.CoreMove false) core.CoreTruncate core.CoreReadRange
    { provider with
        WriteRangeFn = Some core.CoreWriteRange
        ReplaceFn = Some (core.CoreMove true)
        Documents = HookDocuments (fun _ -> hooks)
        AnchorFn = Some core.CoreAnchor }

/// A durable provider must implement ordered flush, range writes and atomic replacement.
let createDurableProvider store rename truncate readRange writeRange replace flush =
    let provider = createProviderWithHooks store rename truncate readRange
    { provider with WriteRangeFn = Some writeRange; ReplaceFn = Some replace; FlushFn = Some flush }

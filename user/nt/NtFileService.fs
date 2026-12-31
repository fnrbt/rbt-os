module NtFileService

// NT file semantics over one CowFs volume: names, handles, share modes, delete
// dispositions, links, streams, attributes, EAs, byte range locks, change
// notification, oplocks, reparse points, sparse files and section pins.
//
// One Volume is the only NT owner of its CowFs volume. Scoped CowFs providers may
// use the same store, but each access asks the open table first (see permits), and
// all calls, theirs included, are serial.
// Each request is one CowFs transaction. The open table changes only after that
// transaction commits, so a failed request leaves both as they were.
//
// Three identities are kept apart. A file is a CowFs object. A link is a
// directory entry: (parent, folded name), or just the object for a directory,
// which has one. A stream is a CowFs stream, the default one having the file's id.
//
// Each live grant's root seals an island: the directories below it and not below
// a nested root. Links and moves stay within one island, so nothing can be
// aliased or carried across the edge of a scope, even by a client that sees both
// sides. A reparse point leads nowhere outside its island, nor outside the scope
// of the client which set it.
//
// Nothing here waits. A request which NT would leave pending gets a ticket, and
// its completion is polled for through any handle to the same file object. One
// which must wait for an oplock break fails with STATUS_OPLOCK_BREAK_IN_PROGRESS,
// changes nothing, and is to be sent again.

// ---------------------------------------------------------------------------
// NT constants
// ---------------------------------------------------------------------------

[<Literal>]
let private StatusPending = 0x103u
[<Literal>]
let private BreakInProgress = 0x108u
[<Literal>]
let private NotifyCleanup = 0x10Bu
[<Literal>]
let private NotifyEnumDir = 0x10Cu
[<Literal>]
let private BufferOverflow = 0x80000005u
[<Literal>]
let private NoMoreFiles = 0x80000006u
[<Literal>]
let private InvalidHandle = 0xC0000008u
[<Literal>]
let private InvalidParameter = 0xC000000Du
[<Literal>]
let private InvalidDeviceRequest = 0xC0000010u
[<Literal>]
let private EndOfFile = 0xC0000011u
[<Literal>]
let private NotMappedView = 0xC0000019u
[<Literal>]
let private InvalidFileForSection = 0xC0000020u
[<Literal>]
let private AccessDenied = 0xC0000022u
[<Literal>]
let private BufferTooSmall = 0xC0000023u
[<Literal>]
let private ObjectNameInvalid = 0xC0000033u
[<Literal>]
let private ObjectNameNotFound = 0xC0000034u
[<Literal>]
let private ObjectNameCollision = 0xC0000035u
[<Literal>]
let private ObjectPathNotFound = 0xC000003Au
[<Literal>]
let private SectionTooBig = 0xC0000040u
[<Literal>]
let private SharingViolation = 0xC0000043u
[<Literal>]
let private NoEasOnFile = 0xC0000052u
[<Literal>]
let private FileLockConflict = 0xC0000054u
[<Literal>]
let private LockNotGranted = 0xC0000055u
[<Literal>]
let private DeletePending = 0xC0000056u
[<Literal>]
let private PrivilegeNotHeld = 0xC0000061u
[<Literal>]
let private RangeNotLocked = 0xC000007Eu
[<Literal>]
let private DiskFull = 0xC000007Fu
[<Literal>]
let private InsufficientResources = 0xC000009Au
[<Literal>]
let private FileIsADirectory = 0xC00000BAu
[<Literal>]
let private NotSupported = 0xC00000BBu
[<Literal>]
let private NotSameDevice = 0xC00000D4u
[<Literal>]
let private OplockNotGranted = 0xC00000E2u
[<Literal>]
let private InvalidOplockProtocol = 0xC00000E3u
[<Literal>]
let private UnexpectedIoError = 0xC00000E9u
[<Literal>]
let private DirectoryNotEmpty = 0xC0000101u
[<Literal>]
let private FileCorrupt = 0xC0000102u
[<Literal>]
let private NotADirectory = 0xC0000103u
[<Literal>]
let private TooManyOpenedFiles = 0xC000011Fu
[<Literal>]
let private MappedFileSizeZero = 0xC000011Eu
[<Literal>]
let private Cancelled = 0xC0000120u
[<Literal>]
let private CannotDelete = 0xC0000121u
[<Literal>]
let private FileDeleted = 0xC0000123u
[<Literal>]
let private FileClosed = 0xC0000128u
[<Literal>]
let private InvalidLockRange = 0xC00001A1u
[<Literal>]
let private NoSuchTicket = 0xC0000225u // STATUS_NOT_FOUND
[<Literal>]
let private Retry = 0xC000022Du
[<Literal>]
let private UserMappedFile = 0xC0000243u
[<Literal>]
let private TooManyLinks = 0xC0000265u
[<Literal>]
let private VolumeDismounted = 0xC000026Eu
[<Literal>]
let private NotAReparsePoint = 0xC0000275u
[<Literal>]
let private ReparseTagMismatch = 0xC0000277u
[<Literal>]
let private ReparseDataInvalid = 0xC0000278u
[<Literal>]
let private ReparseNotResolved = 0xC0000280u

// Access rights. A directory reads the first three as list, add file and add
// subdirectory.
[<Literal>]
let private ReadData = 0x1u
[<Literal>]
let private WriteData = 0x2u
[<Literal>]
let private AppendData = 0x4u
[<Literal>]
let private ReadEa = 0x8u
[<Literal>]
let private WriteEa = 0x10u
[<Literal>]
let private Execute = 0x20u
[<Literal>]
let private DeleteChild = 0x40u
[<Literal>]
let private ReadAttributes = 0x80u
[<Literal>]
let private WriteAttributes = 0x100u
[<Literal>]
let private Delete = 0x10000u
[<Literal>]
let private ReadControl = 0x20000u
[<Literal>]
let private Synchronize = 0x100000u
[<Literal>]
let private AllRights = 0x001F01FFu
[<Literal>]
let private SystemSecurity = 0x01000000u
[<Literal>]
let private MaximumAllowed = 0x02000000u

[<Literal>]
let private ShareDelete = 4u
[<Literal>]
let private ShareAll = 7u

// Dispositions
[<Literal>]
let private Supersede = 0u
[<Literal>]
let private OpenOnly = 1u
[<Literal>]
let private Create = 2u
[<Literal>]
let private Overwrite = 4u
[<Literal>]
let private OverwriteIf = 5u

// Results of an open, in Reply.Information
[<Literal>]
let private Superseded = 0u
[<Literal>]
let private Opened = 1u
[<Literal>]
let private Created = 2u
[<Literal>]
let private Overwritten = 3u
[<Literal>]
let private Exists = 4u
[<Literal>]
let private DoesNotExist = 5u

// Create options
[<Literal>]
let private DirectoryFile = 0x1u
[<Literal>]
let private NoBuffering = 0x8u
[<Literal>]
let private SyncAlert = 0x10u
[<Literal>]
let private SyncNonAlert = 0x20u
[<Literal>]
let private NonDirectoryFile = 0x40u
[<Literal>]
let private CompleteIfOplocked = 0x100u
[<Literal>]
let private NoEaKnowledge = 0x200u
[<Literal>]
let private DeleteOnClose = 0x1000u
[<Literal>]
let private OpenReparsePoint = 0x200000u
[<Literal>]
let private KnownOptions = 0x00FFFFFFu
// Accepted without effect: every commit is already durable, access pattern hints
// do not matter, and there are no compression or offline files. Refused: tree
// connections, remote instances, open by id, oplock requests as part of an open,
// and the undefined bits.
[<Literal>]
let private SupportedOptions = 0x00E2DB7Fu
// The options NT allows together with DirectoryFile.
[<Literal>]
let private DirectoryOptions = 0x00E0D333u

// Attributes
[<Literal>]
let private AttrReadOnly = 0x1u
[<Literal>]
let private AttrHidden = 0x2u
[<Literal>]
let private AttrSystem = 0x4u
[<Literal>]
let private AttrDirectory = 0x10u
[<Literal>]
let private AttrArchive = 0x20u
[<Literal>]
let private AttrNormal = 0x80u
[<Literal>]
let private AttrTemporary = 0x100u
[<Literal>]
let private AttrSparse = 0x200u
[<Literal>]
let private AttrReparse = 0x400u
// Stored too, but changed only by the requests made for them.
[<Literal>]
let private DerivedAttributes = 0x600u
[<Literal>]
let private StoredAttributes = 0x3127u
// Sparse, reparse point, compressed and encrypted.
[<Literal>]
let private UnsupportedAttributes = 0x4E00u
[<Literal>]
let private KnownAttributes = 0x7FF7u

// Changes to report, as FILE_ACTION values
[<Literal>]
let private Added = 1u
[<Literal>]
let private Removed = 2u
[<Literal>]
let private Modified = 3u
[<Literal>]
let private RenamedOld = 4u
[<Literal>]
let private RenamedNew = 5u
[<Literal>]
let private AddedStream = 6u
[<Literal>]
let private RemovedStream = 7u
[<Literal>]
let private ModifiedStream = 8u

// FILE_NOTIFY_CHANGE filters
[<Literal>]
let private OnFileName = 0x1u
[<Literal>]
let private OnFolderName = 0x2u
[<Literal>]
let private OnAttributes = 0x4u
[<Literal>]
let private OnSize = 0x8u
[<Literal>]
let private OnLastWrite = 0x10u
[<Literal>]
let private OnLastAccess = 0x20u
[<Literal>]
let private OnCreation = 0x40u
[<Literal>]
let private OnEa = 0x80u
[<Literal>]
let private OnStreamName = 0x200u
[<Literal>]
let private OnStreamSize = 0x400u
[<Literal>]
let private OnStreamWrite = 0x800u
[<Literal>]
let private KnownFilters = 0xFFFu

// Oplock levels as requested, and what they break to, as FILE_OPLOCK_BROKEN_TO
[<Literal>]
let private LevelOne = 1u
[<Literal>]
let private LevelTwo = 2u
[<Literal>]
let private LevelBatch = 3u
[<Literal>]
let private LevelFilter = 4u
[<Literal>]
let private ToLevelTwo = 7u
[<Literal>]
let private ToNone = 8u

// Kinds of section pin. A read-only data section is 0.
[<Literal>]
let private PinWritable = 1u
[<Literal>]
let private PinImage = 2u

// Kinds of ticket
[<Literal>]
let private ForLock = 1
[<Literal>]
let private ForNotice = 2
[<Literal>]
let private ForOplock = 3

// ---------------------------------------------------------------------------
// Limits and storage
// ---------------------------------------------------------------------------

// CowFs metadata tags of this module. Other tags on an object are never touched,
// and no request can name a tag: EAs are one opaque list under their own.
[<Literal>]
let private BasicTag = 0x4E // 'N': u32 attributes, then four u64 times
[<Literal>]
let private EaTag = 0x4F // an NtFileNames.mergeEa list; absent if empty
[<Literal>]
let private SparseTag = 0x50 // u64 ids of the sparse named streams; absent if none
[<Literal>]
let private ReparseTag = 0x51 // u64 root of the scope it was set in, then the client's buffer
[<Literal>]
let private ReserveTag = 0x52 // u64 stream id and u64 bytes of each preallocated stream; absent if none
[<Literal>]
let private BasicBytes = 36

[<Literal>]
let private MaxOffset = 0x7FFFFFFFFFFFFFFFUL
[<Literal>]
let private MinusOne = 0xFFFFFFFFFFFFFFFFUL
[<Literal>]
let private MinusTwo = 0xFFFFFFFFFFFFFFFEUL
[<Literal>]
let private ClusterBytes = 4096UL
[<Literal>]
let private MaxHandles = 65536
[<Literal>]
let private MaxLinks = 1024
// More than the components which fit in the longest NT path. Only a damaged
// directory tree is deeper.
[<Literal>]
let private MaxDepth = 32768
// Reparse points followed by one path.
[<Literal>]
let private MaxHops = 63
// Per client: tickets until polled, locks held or waited for, and watches.
[<Literal>]
let private MaxTickets = 1024
[<Literal>]
let private MaxLocks = 8192
[<Literal>]
let private MaxWatches = 1024
// Bytes of changes kept for one watch, and for all of a client.
[<Literal>]
let private MaxNotice = 65536
[<Literal>]
let private MaxBacklog = 1048576
// Allocated ranges in one reply.
[<Literal>]
let private MaxRanges = 4096

// ---------------------------------------------------------------------------
// Public types
// ---------------------------------------------------------------------------

type Request = {
    Op: int
    Handle: uint64
    Related: uint64
    Name: byte[]
    Access: uint32
    Share: uint32
    Disposition: uint32
    Options: uint32
    Attributes: uint32
    Creation: uint64
    LastAccess: uint64
    LastWrite: uint64
    Change: uint64
    Offset: uint64
    Length: int
    Data: byte[]
    Flag: bool
}

type Reply = {
    Status: uint32
    Information: uint32
    Handle: uint64
    Id: uint64
    Size: uint64
    Allocation: uint64 // set by open, query and the enumerations; free space for op 18
    Attributes: uint32
    Creation: uint64
    LastAccess: uint64
    LastWrite: uint64
    Change: uint64
    Links: uint32
    Pending: bool
    Name: byte[]
    Data: byte[]
}

let request (op: int) : Request =
    { Op = op; Handle = 0UL; Related = 0UL; Name = [||]; Access = 0u; Share = 0u
      Disposition = 0u; Options = 0u; Attributes = 0u; Creation = 0UL; LastAccess = 0UL
      LastWrite = 0UL; Change = 0UL; Offset = 0UL; Length = 0; Data = [||]; Flag = false }

let private noReply : Reply =
    { Status = 0u; Information = 0u; Handle = 0UL; Id = 0UL; Size = 0UL; Allocation = 0UL
      Attributes = 0u; Creation = 0UL; LastAccess = 0UL; LastWrite = 0UL; Change = 0UL
      Links = 0u; Pending = false; Name = [||]; Data = [||] }

let private refuse (status: uint32) : Reply = { noReply with Status = status }

let private answer (result: Result<Reply, uint32>) : Reply =
    match result with
    | Ok reply -> reply
    | Error status -> refuse status

// ---------------------------------------------------------------------------
// Private state. Field names differ from those of Reply and Request.
// ---------------------------------------------------------------------------

/// A directory on the way to an open file, as it was named then. Only a hint.
type private Hint = { Dir: int64; Label: byte[] }

/// An NT file object. Duplicated handles share one.
type private Open = {
    Serial: uint64
    Party: uint64 // the Stamp of its client
    File: int64
    Stream: int64 // equals File for the default stream or a directory
    Folder: bool // File is a directory, though Stream may be a named one
    Named: bool
    mutable StreamLeaf: byte[]
    Uses: uint32 // which of read, write and delete it holds, as share bits
    Sharing: uint32
    OnClose: bool
    Trail: Hint[]
    mutable Parent: int64
    mutable Leaf: byte[] // stored spelling; empty for the scope root
    mutable Linked: bool // the link it was opened by still exists
    mutable StreamLinked: bool
    mutable LinkDoomed: bool // delete pending, the same in all opens of the link
    mutable StreamDoomed: bool // likewise for a named stream
    mutable Frozen: uint32 // times this file object no longer updates
    mutable Users: int // handles not yet cleaned up; the open is active above 0
    mutable Refs: int // handles not yet closed
    mutable Listing: CowFs.Entry[]
    mutable Listed: bool
}

type private Token = { Value: uint64; Rights: uint32; Target: Open; mutable Cleaned: bool }

/// A byte range lock, held or wanted. As in NT its owner is a file object, a process
/// and a key: processes which share a file object do not share its locks.
type private Range = {
    LockOpen: uint64 // Serial of the file object
    LockProcess: uint64 // the client's word for it, only compared
    LockParty: uint64
    LockStream: int64
    LockKey: uint32
    From: uint64
    Span: uint64
    Alone: bool // exclusive
}

/// A pending request. Once Done, its Verdict waits to be polled.
type private Ticket = {
    Number: uint64
    Waiter: Open
    Sort: int
    Room: int // bytes for changes, for a notification
    Want: Range // for a lock
    mutable Done: bool
    mutable Verdict: Reply
}

/// What a file object wants to know about its directory, as its first request
/// said. Changes collect in Queue while no request is pending.
type private Watch = {
    Watcher: Open
    Filter: uint32
    Deep: bool
    Limit: int
    mutable Queue: byte[] // FILE_NOTIFY_INFORMATION
    mutable Tail: int // offset of the last record in Queue, or -1
    mutable Lost: bool // changes were dropped, so the client must enumerate
}

/// A granted oplock. While Breaking is not zero, its holder has yet to
/// acknowledge the break, and whatever conflicts must wait.
type private Loan = {
    Lender: Open
    mutable Stub: uint64 // Number of its ticket
    mutable Level: uint32
    mutable Breaking: uint32
    mutable Leaving: bool // acknowledged by a promise to close, which must still happen
}

/// Sections of one kind made through one handle. They last until its close.
type private Pin = { Grip: uint64; Body: Open; Kind: uint32; mutable Times: int }

[<Literal>]
let PageCacheBytes = 4096

[<Literal>]
let private MaxCachedPages = 1024

[<Literal>]
let private PageHashSlots = 2048

[<Literal>]
let private PageHashMask = 2047

/// One 4 KiB cached file-data page shared directly across zero-copy reads and
/// RO / COW section views (never copied into private RAM on section map).
type CachedPage = {
    PageId: uint64
    StreamId: int64
    PageIndex: int64
    Data: byte[]
    mutable ValidBytes: int
    mutable PinCount: int
    mutable Generation: uint64
    mutable LastUse: uint64
}

/// Zero-copy slice view pointing directly into a cached or private 4 KiB page.
type PageSlice = {
    PageId: uint64
    Data: byte[]
    Offset: int
    Length: int
}

/// Result of a zero-copy slice read (0 intermediate byte[] allocations or copies).
type ZeroCopyReadResult = {
    Status: uint32
    Information: uint32
    Size: uint64
    Slices: PageSlice[]
}

/// Zero-copy page cache, bulk I/O, and RO/COW section fast-path telemetry.
type ZeroCopyStats = {
    mutable CacheHits: int64
    mutable CacheMisses: int64
    mutable ZeroCopyReads: int64
    mutable ZeroCopyBytesRead: int64
    mutable ZeroCopyWrites: int64
    mutable ZeroCopyBytesWritten: int64
    mutable SectionMapsFastPath: int64
    mutable SectionSharedPagesMapped: int64
    mutable SectionCowFaults: int64
    mutable IntermediateCopiesAvoided: int64
}

type SectionProtection =
    | SectionReadOnly
    | SectionCopyOnWrite
    | SectionExecuteRead
    | SectionReadWrite

/// Zero-copy file-backed section view (RO, RX image, COW, or RW) directly referencing
/// cached file pages. Private pages are allocated lazily ONLY on COW write faults.
type MappedSectionView = {
    Handle: uint64
    StreamId: int64
    PinKind: uint32
    FileOffset: int64
    ViewSize: int64
    Protection: SectionProtection
    PageCount: int
    SharedPages: CachedPage[]
    PrivatePages: byte[] option[]
    CopyBytesOnMap: int64
    mutable CowFaultCount: int
    mutable Active: bool
#if !HOST_TEST
    mutable KernelRegion: UserProcess.SharedRegion option
#endif
}

/// Tokens is in order of Value. Values are never reused within a volume, and are
/// only looked up in their own binding.
type private Binding = {
    Holder: uint64
    Generation: uint64
    Stamp: uint64 // unlike a holder, never reused
    Live: unit -> bool
    Root: int64
    Ceiling: uint32
    Traverse: bool // directories, and nothing else, may also be opened for Execute
    Tokens: ResizeArray<Token>
    mutable Revoked: bool
}

type Volume = private {
    Cow: CowFs.Volume
    Clock: unit -> uint64
    Bindings: ResizeArray<Binding>
    Opens: ResizeArray<Open>
    Tickets: ResizeArray<Ticket> // in order of request
    Locks: ResizeArray<Range>
    Watches: ResizeArray<Watch>
    Loans: ResizeArray<Loan>
    Pins: ResizeArray<Pin>
    PageCache: ResizeArray<CachedPage>
    PageIndexMap: int[] // open-addressed hash table -> index in PageCache (-1 = empty, -2 = tombstone)
    mutable CacheClock: uint64
    mutable NextPageId: uint64
    Stats: ZeroCopyStats
    mutable LastSerial: uint64
    mutable Busy: bool
    mutable Dirty: bool // revoked again since the last sweep began
}

type Client = private { Owner: Volume; Bound: Binding }

let private newStats () : ZeroCopyStats =
    { CacheHits = 0L; CacheMisses = 0L; ZeroCopyReads = 0L; ZeroCopyBytesRead = 0L
      ZeroCopyWrites = 0L; ZeroCopyBytesWritten = 0L; SectionMapsFastPath = 0L
      SectionSharedPagesMapped = 0L; SectionCowFaults = 0L; IntermediateCopiesAvoided = 0L }

let private pageHashSlot (streamId: int64) (pageIdx: int64) : int =
    let h = (streamId * 2654435761L) ^^^ (pageIdx * 0x45D9F3BL)
    int ((h ^^^ (h >>> 17)) &&& int64 PageHashMask)

let private rebuildPageMap (v: Volume) : unit =
    let map = v.PageIndexMap
    for i = 0 to PageHashSlots - 1 do map.[i] <- -1
    for i = 0 to v.PageCache.Count - 1 do
        let p = v.PageCache.[i]
        let mutable slot = pageHashSlot p.StreamId p.PageIndex
        while map.[slot] >= 0 do slot <- (slot + 1) &&& PageHashMask
        map.[slot] <- i

let private insertPageInMap (v: Volume) (cacheIdx: int) : unit =
    let p = v.PageCache.[cacheIdx]
    let map = v.PageIndexMap
    let mutable slot = pageHashSlot p.StreamId p.PageIndex
    while map.[slot] >= 0 do slot <- (slot + 1) &&& PageHashMask
    map.[slot] <- cacheIdx

let private findCachedPageIndex (v: Volume) (streamId: int64) (pageIdx: int64) : int =
    if v.PageCache.Count = 0 then -1
    else
        let map = v.PageIndexMap
        let mutable slot = pageHashSlot streamId pageIdx
        let mutable steps = 0
        let mutable found = -1
        while steps < PageHashSlots && found < 0 do
            let idx = map.[slot]
            if idx = -1 then steps <- PageHashSlots
            elif idx >= 0 then
                let p = v.PageCache.[idx]
                if p.StreamId = streamId && p.PageIndex = pageIdx then found <- idx
                else
                    slot <- (slot + 1) &&& PageHashMask
                    steps <- steps + 1
            else
                slot <- (slot + 1) &&& PageHashMask
                steps <- steps + 1
        found

let private evictOneUnpinned (v: Volume) : unit =
    if v.PageCache.Count >= MaxCachedPages then
        let mutable victim = -1
        let mutable oldest = 0xFFFFFFFFFFFFFFFFUL
        for i = 0 to v.PageCache.Count - 1 do
            let p = v.PageCache.[i]
            if p.PinCount = 0 && p.LastUse < oldest then
                oldest <- p.LastUse
                victim <- i
        if victim >= 0 then
            let last = v.PageCache.Count - 1
            if victim <> last then v.PageCache.[victim] <- v.PageCache.[last]
            v.PageCache.RemoveAt last
            rebuildPageMap v

/// Coherently invalidate cached pages of `streamId` overlapping `[fromOffset, toOffset)`.
/// Pinned section pages remain pinned and bump generation; unpinned pages are evicted.
let private invalidateCachedRange (v: Volume) (streamId: int64) (fromOffset: int64) (toOffset: int64) : unit =
    if v.PageCache.Count > 0 then
        let firstPage = if fromOffset <= 0L then 0L else fromOffset / int64 PageCacheBytes
        let lastPage =
            if toOffset = 0x7FFFFFFFFFFFFFFFL then 0x7FFFFFFFFFFFFFFFL
            elif toOffset <= fromOffset then firstPage
            else (toOffset - 1L) / int64 PageCacheBytes
        let mutable removed = false
        for i = v.PageCache.Count - 1 downto 0 do
            let p = v.PageCache.[i]
            if p.StreamId = streamId && p.PageIndex >= firstPage && p.PageIndex <= lastPage then
                p.Generation <- p.Generation + 1UL
                if p.PinCount = 0 then
                    let last = v.PageCache.Count - 1
                    if i <> last then v.PageCache.[i] <- v.PageCache.[last]
                    v.PageCache.RemoveAt last
                    removed <- true
        if removed then rebuildPageMap v

// ---------------------------------------------------------------------------
// Transactions
// ---------------------------------------------------------------------------

// The first failure of a transaction. Every helper below does nothing after it,
// so a body can run straight through, and then nothing is committed.
type private Trap = { mutable Code: uint32 }

/// A change to the entry Title of directory Spot, or to Spot itself if empty.
type private Incident = { Spot: int64; Title: byte[]; Action: uint32; Mask: uint32 }

/// An incident as one watch is to see it.
type private Notice = { Audience: Watch; What: uint32; Relative: byte[] }

type private Work = {
    Tx: CowFs.Tx
    Now: uint64
    Trap: Trap
    Vol: Volume
    Incidents: ResizeArray<Incident>
    Notices: ResizeArray<Notice>
}

let private failed (w: Work) : bool = w.Trap.Code <> 0u

let private fail (w: Work) (status: uint32) : unit =
    if w.Trap.Code = 0u then w.Trap.Code <- status

let private need (w: Work) (condition: bool) (status: uint32) : unit =
    if not condition then fail w status

let private scopeStatus (e: VfsScope.ScopeError) : uint32 =
    match e with
    | VfsScope.Revoked -> VolumeDismounted
    | VfsScope.InvalidPath -> ObjectNameInvalid
    | VfsScope.Denied -> AccessDenied
    | VfsScope.QuotaExceeded -> DiskFull
    | VfsScope.EntryLimitExceeded -> InsufficientResources
    | VfsScope.NotFound -> ObjectNameNotFound
    | VfsScope.AlreadyExists -> ObjectNameCollision
    | VfsScope.IsDirectory -> FileIsADirectory
    | VfsScope.NotDirectory -> NotADirectory
    | VfsScope.NotEmpty -> DirectoryNotEmpty
    | VfsScope.BackendError -> UnexpectedIoError
    | VfsScope.Unsupported -> NotSupported
    | VfsScope.Closed -> FileClosed
    | VfsScope.InvalidRange -> InvalidParameter
    | VfsScope.Uncertain -> UnexpectedIoError
    | VfsScope.Changed -> 0xC0000059u // STATUS_REVISION_MISMATCH
    | VfsScope.Conflict -> 0xC0190001u // STATUS_TRANSACTIONAL_CONFLICT

let private take (w: Work) (fallback: 'a) (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error e ->
        fail w (scopeStatus e)
        fallback

/// Ask the holder's callback, and remember a refusal for good.
let private alive (b: Binding) : bool =
    if not b.Revoked && not (b.Live ()) then b.Revoked <- true
    // The callback may itself have revoked the client.
    not b.Revoked

// ---------------------------------------------------------------------------
// CowFs, inside a transaction
// ---------------------------------------------------------------------------

let private noInfo : CowFs.ObjectInfo = { Id = 0L; Directory = false; Links = 0; Length = 0L }

let private infoOf (w: Work) (id: int64) : CowFs.ObjectInfo =
    if failed w then noInfo else take w noInfo (CowFs.info w.Tx id)

let private parentOf (w: Work) (id: int64) : int64 =
    if failed w then CowFs.rootId else take w CowFs.rootId (CowFs.parent w.Tx id)

let private lookup (w: Work) (parent: int64) (name: byte[]) : CowFs.Entry option =
    if failed w then None else take w None (CowFs.lookupEntry w.Tx parent name NtFileNames.fold)

let private entriesOf (w: Work) (dir: int64) : CowFs.Entry[] =
    if failed w then [||] else take w [||] (CowFs.entries w.Tx dir)

let private createObject (w: Work) (parent: int64) (name: byte[]) (folder: bool) : int64 =
    if failed w then 0L
    else (take w noInfo (CowFs.createObject w.Tx parent name NtFileNames.fold folder)).Id

let private unlinkEntry (w: Work) (parent: int64) (name: byte[]) : unit =
    if not (failed w) then take w () (CowFs.unlinkEntry w.Tx parent name NtFileNames.fold)

let private streamsOf (w: Work) (file: int64) : CowFs.StreamInfo[] =
    if failed w then [||] else take w [||] (CowFs.streams w.Tx file)

let private unlinkStream (w: Work) (file: int64) (name: byte[]) : unit =
    if not (failed w) then take w () (CowFs.unlinkStream w.Tx file name NtFileNames.fold)

let private resizeStream (w: Work) (stream: int64) (size: int64) : unit =
    if not (failed w) then take w () (CowFs.resizeStream w.Tx stream size)

let private getMeta (w: Work) (id: int64) (tag: int) : byte[] =
    if failed w then [||]
    else
        match take w None (CowFs.getMeta w.Tx id tag) with
        | Some data -> data
        | None -> [||]

let private setMeta (w: Work) (id: int64) (tag: int) (data: byte[]) : unit =
    if not (failed w) then
        take w () (CowFs.setMeta w.Tx id tag (if data.Length = 0 then None else Some data))

let private sameName (a: byte[]) (b: byte[]) : bool =
    NtFileNames.same (NtFileNames.fold a) (NtFileNames.fold b)

/// The id of a named stream, or 0.
let private findStream (w: Work) (file: int64) (name: byte[]) : int64 =
    let streams = streamsOf w file
    let mutable found = 0L
    for i = 0 to streams.Length - 1 do
        if streams.[i].Id <> file && sameName streams.[i].Name name then found <- streams.[i].Id
    found

let private createStream (w: Work) (file: int64) (name: byte[]) : int64 =
    if failed w then 0L
    else
        let none : CowFs.StreamInfo = { Name = [||]; Id = 0L; Length = 0L }
        (take w none (CowFs.createStream w.Tx file name NtFileNames.fold)).Id

let private streamSize (w: Work) (file: int64) (stream: int64) : int64 =
    if failed w then 0L
    elif stream = file then (infoOf w file).Length
    else
        let none : CowFs.StreamInfo = { Name = [||]; Id = 0L; Length = 0L }
        (take w none (CowFs.streamInfo w.Tx stream)).Length

/// The current name of a directory. Try the name it was reached by before
/// searching its parent.
let private labelOf (w: Work) (trail: Hint[]) (parent: int64) (dir: int64) : byte[] =
    let mutable label : byte[] = [||]
    for i = 0 to trail.Length - 1 do
        if label.Length = 0 && trail.[i].Dir = dir then
            match lookup w parent trail.[i].Label with
            | Some entry when entry.Info.Id = dir -> label <- entry.Name
            | _ -> ()
    if label.Length = 0 then
        let entries = entriesOf w parent
        for i = 0 to entries.Length - 1 do
            if entries.[i].Info.Id = dir then label <- entries.[i].Name
        need w (label.Length > 0) FileCorrupt
    label

/// name preceded by one UTF-16LE character.
let private prefixed (mark: byte) (name: byte[]) : byte[] =
    let b = Array.zeroCreate<byte> (name.Length + 2)
    b.[0] <- mark
    Array.blit name 0 b 2 name.Length
    b

// ---------------------------------------------------------------------------
// Attributes and times
// ---------------------------------------------------------------------------

type private Basic = { Attr: uint32; Born: uint64; Used: uint64; Wrote: uint64; Changed: uint64 }

let private hasAny (bits: uint32) (mask: uint32) : bool = (bits &&& mask) <> 0u
let private hasAll (bits: uint32) (mask: uint32) : bool = (bits &&& mask) = mask

let private get64 (b: byte[]) (at: int) : uint64 =
    let mutable n = 0UL
    for i = 7 downto 0 do n <- (n <<< 8) ||| uint64 b.[at + i]
    n

let private put64 (b: byte[]) (at: int) (n: uint64) : unit =
    for i = 0 to 7 do b.[at + i] <- byte ((n >>> (8 * i)) &&& 255UL)

let private put32 (b: byte[]) (at: int) (n: uint32) : unit =
    for i = 0 to 3 do b.[at + i] <- byte ((n >>> (8 * i)) &&& 255u)

/// Report a change to a watched volume, if this transaction commits.
let private note (w: Work) (spot: int64) (title: byte[]) (action: uint32) (mask: uint32) : unit =
    if mask <> 0u && w.Vol.Watches.Count > 0 && not (failed w) then
        w.Incidents.Add { Spot = spot; Title = title; Action = action; Mask = mask }

let private noteName (w: Work) (parent: int64) (leaf: byte[]) (action: uint32) (folder: bool) : unit =
    note w parent leaf action (if folder then OnFolderName else OnFileName)

/// A scope root is known here by no name, so changes to its streams are not told.
let private noteStream (w: Work) (parent: int64) (leaf: byte[]) (stream: byte[]) (action: uint32) (mask: uint32) : unit =
    if leaf.Length > 0 then note w parent (Array.append leaf (prefixed 58uy stream)) action mask

/// Report a change to an open file, under the name it was opened by.
let private noteOpen (w: Work) (o: Open) (mask: uint32) : unit =
    if o.Linked then
        if o.Folder then note w o.File [||] Modified mask else note w o.Parent o.Leaf Modified mask

/// An object which this module has never described has no attributes or times.
let private getBasic (w: Work) (id: int64) : Basic =
    let raw = getMeta w id BasicTag
    if raw.Length = BasicBytes then
        let attr = uint32 raw.[0] ||| (uint32 raw.[1] <<< 8) ||| (uint32 raw.[2] <<< 16) ||| (uint32 raw.[3] <<< 24)
        { Attr = attr &&& (StoredAttributes ||| DerivedAttributes)
          Born = get64 raw 4; Used = get64 raw 12; Wrote = get64 raw 20; Changed = get64 raw 28 }
    else
        need w (raw.Length = 0) FileCorrupt
        { Attr = 0u; Born = 0UL; Used = 0UL; Wrote = 0UL; Changed = 0UL }

let private setBasic (w: Work) (id: int64) (basic: Basic) : unit =
    let raw = Array.zeroCreate<byte> BasicBytes
    for i = 0 to 3 do raw.[i] <- byte ((basic.Attr >>> (8 * i)) &&& 255u)
    put64 raw 4 basic.Born
    put64 raw 12 basic.Used
    put64 raw 20 basic.Wrote
    put64 raw 28 basic.Changed
    setMeta w id BasicTag raw

let private newBasic (w: Work) (attr: uint32) : Basic =
    { Attr = attr &&& StoredAttributes; Born = w.Now; Used = w.Now; Wrote = w.Now; Changed = w.Now }

// Bits of Open.Frozen
[<Literal>]
let private FreezeAccess = 1u
[<Literal>]
let private FreezeWrite = 2u
[<Literal>]
let private FreezeChange = 4u

/// Record a change to the metadata of an object.
let private touch (w: Work) (id: int64) (frozen: uint32) : unit =
    if not (hasAny frozen FreezeChange) then
        let old = getBasic w id
        setBasic w id { old with Changed = w.Now }

/// Record a change to the entries of a directory.
let private touchFolder (w: Work) (id: int64) : unit =
    let old = getBasic w id
    setBasic w id { old with Wrote = w.Now; Changed = w.Now }
    note w id [||] Modified OnLastWrite

/// Record a change to the data, and perhaps the size, of any stream of an open file.
let private touchData (w: Work) (o: Open) (resized: bool) : unit =
    let old = getBasic w o.File
    let attr = if o.Folder then old.Attr else old.Attr ||| AttrArchive
    setBasic w o.File
        { old with
            Attr = attr
            Wrote = (if hasAny o.Frozen FreezeWrite then old.Wrote else w.Now)
            Changed = (if hasAny o.Frozen FreezeChange then old.Changed else w.Now) }
    if o.Named && o.Linked && o.StreamLinked then
        noteStream w o.Parent o.Leaf o.StreamLeaf ModifiedStream
            (OnStreamWrite ||| (if resized then OnStreamSize else 0u))
    noteOpen w o
        ((if hasAny o.Frozen FreezeWrite then 0u else OnLastWrite) |||
         (if resized && not o.Named then OnSize else 0u) |||
         (if attr <> old.Attr then OnAttributes else 0u))

/// Set or clear a derived attribute of an open file.
let private markFile (w: Work) (o: Open) (bit: uint32) (on: bool) : unit =
    let old = getBasic w o.File
    setBasic w o.File
        { old with
            Attr = (if on then old.Attr ||| bit else old.Attr &&& ~~~bit)
            Changed = (if hasAny o.Frozen FreezeChange then old.Changed else w.Now) }
    noteOpen w o OnAttributes

/// The ids of the named streams of a file which are sparse, 8 bytes each.
let private sparseStreams (w: Work) (file: int64) : byte[] =
    let ids = getMeta w file SparseTag
    need w (ids.Length % 8 = 0) FileCorrupt
    if failed w then [||] else ids

let private isListed (ids: byte[]) (stream: int64) : bool =
    let mutable at = 0
    while at < ids.Length && int64 (get64 ids at) <> stream do at <- at + 8
    at < ids.Length

/// Set or clear the sparse mark of a named stream. This also forgets streams
/// which have gone. Their ids are never reused, so that need not happen sooner.
let private markStream (w: Work) (file: int64) (stream: int64) (on: bool) : unit =
    let old = sparseStreams w file
    if on <> isListed old stream then
        let streams = streamsOf w file
        let kept = ResizeArray<int64>()
        for i = 0 to streams.Length - 1 do
            let id = streams.[i].Id
            if id <> file && id <> stream && isListed old id then kept.Add id
        if on then kept.Add stream
        let ids = Array.zeroCreate<byte> (8 * kept.Count)
        for i = 0 to kept.Count - 1 do put64 ids (8 * i) (uint64 kept.[i])
        setMeta w file SparseTag ids

let private visibleAttributes (attr: uint32) (folder: bool) : uint32 =
    if folder then attr ||| AttrDirectory
    elif attr = 0u then AttrNormal
    else attr

/// Whether a stream of a file, or of a directory, is marked as sparse.
let private isSparse (w: Work) (file: int64) (stream: int64) : bool =
    if stream = file then hasAny (getBasic w file).Attr AttrSparse else isListed (sparseStreams w file) stream

/// The preallocated streams of a file: id and bytes, 8 bytes each.
let private reservations (w: Work) (file: int64) : byte[] =
    let raw = getMeta w file ReserveTag
    need w (raw.Length % 16 = 0) FileCorrupt
    if failed w then [||] else raw

let private reservedIn (raw: byte[]) (stream: int64) : uint64 =
    let mutable at = 0
    while at < raw.Length && int64 (get64 raw at) <> stream do at <- at + 16
    if at < raw.Length then get64 raw (at + 8) else 0UL

/// Keep this much allocated to a stream which is not sparse, however short it is,
/// or with 0 only what its data needs. Like markStream, this also forgets streams
/// which have gone. It records a size and stores no data.
let private reserve (w: Work) (file: int64) (stream: int64) (bytes: uint64) : unit =
    let old = reservations w file
    if reservedIn old stream <> bytes then
        let streams = streamsOf w file
        let kept = ResizeArray<uint64>()
        for i = 0 to streams.Length - 1 do
            let id = streams.[i].Id
            let held = reservedIn old id
            if id <> stream && held > 0UL then
                kept.Add (uint64 id)
                kept.Add held
        if bytes > 0UL then
            kept.Add (uint64 stream)
            kept.Add bytes
        let raw = Array.zeroCreate<byte> (8 * kept.Count)
        for i = 0 to kept.Count - 1 do put64 raw (8 * i) kept.[i]
        setMeta w file ReserveTag raw

/// Round up to whole clusters. Those of the longest streams do not fit.
let private clustersOf (size: uint64) : uint64 =
    let whole = (size + (ClusterBytes - 1UL)) / ClusterBytes * ClusterBytes
    if whole > MaxOffset then MaxOffset else whole

/// The AllocationSize of a stream of the given size. As in NT, one which is not
/// sparse is allocated up to its end at least, though CowFs may store less of it.
/// For a sparse one this visits every extent, so only requests which report on a
/// file ask for it, not reads and writes.
let private allocationOf (w: Work) (file: int64) (stream: int64) (size: int64) : uint64 =
    if isSparse w file stream then
        if failed w then 0UL else uint64 (take w 0L (CowFs.allocation w.Tx stream))
    else
        let needed = clustersOf (uint64 size)
        let reserved = reservedIn (reservations w file) stream
        if reserved > needed then reserved else needed

// ---------------------------------------------------------------------------
// Open table
// ---------------------------------------------------------------------------

let private anyOpen (v: Volume) (test: Open -> bool) : bool =
    let mutable i = 0
    while i < v.Opens.Count && not (test v.Opens.[i]) do i <- i + 1
    i < v.Opens.Count

let private eachOpen (v: Volume) (change: Open -> unit) : unit =
    for i = 0 to v.Opens.Count - 1 do change v.Opens.[i]

let private active (o: Open) : bool = o.Users > 0

/// Whether an open came through the given link, which must still exist.
let private onLink (o: Open) (file: int64) (folder: bool) (parent: int64) (name: byte[]) : bool =
    o.Linked && o.File = file && (folder || (o.Parent = parent && sameName o.Leaf name))

let private linkDoomed (v: Volume) (file: int64) (folder: bool) (parent: int64) (name: byte[]) : bool =
    anyOpen v (fun o -> active o && o.LinkDoomed && onLink o file folder parent name)

let private folderDoomed (v: Volume) (dir: int64) : bool = linkDoomed v dir true 0L [||]

let private streamDoomed (v: Volume) (stream: int64) : bool =
    anyOpen v (fun o -> active o && o.StreamDoomed && o.Stream = stream)

/// How many links of a file are delete pending. NT no longer counts these, though
/// each still exists until its last cleanup. One link can have several opens.
let private pendingLinks (v: Volume) (file: int64) : int =
    let found = ResizeArray<Open>()
    eachOpen v (fun o ->
        if active o && o.Linked && o.LinkDoomed && o.File = file then
            let mutable i = 0
            while i < found.Count && not (onLink found.[i] file o.Folder o.Parent o.Leaf) do i <- i + 1
            if i = found.Count then found.Add o)
    found.Count

/// Everything about a stream but its name and handle. Information is the EA size.
let private describe (w: Work) (file: int64) (stream: int64) : Reply =
    let info = infoOf w file
    let basic = getBasic w file
    let size =
        if stream <> file then streamSize w file stream
        elif info.Directory then 0L
        else info.Length
    let attr =
        if stream = file then basic.Attr
        elif isListed (sparseStreams w file) stream then basic.Attr ||| AttrSparse
        else basic.Attr &&& ~~~AttrSparse
    { noReply with
        Information = uint32 (getMeta w file EaTag).Length
        Id = uint64 file
        Size = uint64 size
        Allocation = (if info.Directory && stream = file then 0UL else allocationOf w file stream size)
        Attributes = visibleAttributes attr info.Directory
        Creation = basic.Born
        LastAccess = basic.Used
        LastWrite = basic.Wrote
        Change = basic.Changed
        Links = uint32 (info.Links - pendingLinks w.Vol file) }

/// Mark a link as gone, in cleaned opens too.
let private severLink (v: Volume) (file: int64) (folder: bool) (parent: int64) (name: byte[]) : unit =
    eachOpen v (fun o ->
        if onLink o file folder parent name then
            o.Linked <- false
            o.LinkDoomed <- false)

/// As in IoCheckShareAccess, the rights that count, as FILE_SHARE bits. An open
/// with none, for metadata only, neither suffers nor causes a violation.
let private usesOf (rights: uint32) : uint32 =
    (if hasAny rights (ReadData ||| Execute) then 1u else 0u) |||
    (if hasAny rights (WriteData ||| AppendData) then 2u else 0u) |||
    (if hasAny rights Delete then ShareDelete else 0u)

/// Whether a new use of a stream conflicts with an active open, other than the
/// one with serial except. Both sides must share what the other uses. Across
/// streams only deletion counts, and only by an open of the whole file.
let private clashes (v: Volume) (except: uint64) (file: int64) (stream: int64) (uses: uint32) (sharing: uint32) : bool =
    uses <> 0u &&
    anyOpen v (fun o ->
        active o && o.Serial <> except && o.File = file && o.Uses <> 0u &&
        (if o.Stream = stream then
            hasAny uses (~~~o.Sharing) || hasAny o.Uses (~~~sharing)
         else
            (stream = file && hasAny uses ShareDelete && not (hasAny o.Sharing ShareDelete)) ||
            (not o.Named && hasAny o.Uses ShareDelete && not (hasAny sharing ShareDelete))))

let private nextSerial (v: Volume) : uint64 =
    v.LastSerial <- v.LastSerial + 1UL
    v.LastSerial

/// The index of a handle, or -1.
let private findToken (b: Binding) (value: uint64) : int =
    let mutable low = 0
    let mutable high = b.Tokens.Count
    while low < high do
        let middle = (low + high) / 2
        if b.Tokens.[middle].Value < value then low <- middle + 1 else high <- middle
    if low < b.Tokens.Count && b.Tokens.[low].Value = value then low else -1

/// The directory or file which a request's Related handle names. Zero means the
/// scope root, and gives None.
let private findRelated (b: Binding) (value: uint64) : Result<Open option, uint32> =
    if value = 0UL then Ok None
    else
        let i = findToken b value
        if i < 0 then Error InvalidHandle
        elif b.Tokens.[i].Cleaned then Error FileClosed
        elif b.Tokens.[i].Target.Named then Error InvalidParameter
        else Ok (Some b.Tokens.[i].Target)

// ---------------------------------------------------------------------------
// Tickets
// ---------------------------------------------------------------------------

let private noRange : Range =
    { LockOpen = 0UL; LockProcess = 0UL; LockParty = 0UL; LockStream = 0L; LockKey = 0u
      From = 0UL; Span = 0UL; Alone = false }

/// Whether a client has as many tickets as it may.
let private crowded (v: Volume) (party: uint64) : bool =
    let mutable count = 0
    for i = 0 to v.Tickets.Count - 1 do
        if v.Tickets.[i].Waiter.Party = party then count <- count + 1
    count >= MaxTickets

let private enqueue (v: Volume) (o: Open) (sort: int) (room: int) (want: Range) : Reply =
    let x : Ticket =
        { Number = nextSerial v; Waiter = o; Sort = sort; Room = room; Want = want; Done = false; Verdict = noReply }
    v.Tickets.Add x
    { noReply with Status = StatusPending; Id = x.Number; Pending = true }

let private conclude (x: Ticket) (reply: Reply) : unit =
    x.Verdict <- { reply with Id = x.Number }
    x.Done <- true

/// The index of a ticket of a file object, or -1.
let private findTicket (v: Volume) (o: Open) (number: uint64) : int =
    let mutable i = 0
    while i < v.Tickets.Count &&
          not (v.Tickets.[i].Number = number && v.Tickets.[i].Waiter.Serial = o.Serial) do i <- i + 1
    if i < v.Tickets.Count then i else -1

// ---------------------------------------------------------------------------
// Oplocks held
// ---------------------------------------------------------------------------

let private tellLender (v: Volume) (x: Loan) (level: uint32) : unit =
    let i = findTicket v x.Lender x.Stub
    if i >= 0 && not v.Tickets.[i].Done then conclude v.Tickets.[i] { noReply with Information = level }

/// Break the oplocks which hits selects, except those of the open with serial
/// self, and say whether the caller must wait for an acknowledgment. Level 2 ones
/// break only if both is set, but then also for self, and without a wait. A
/// filter oplock always breaks to nothing.
let private contest (v: Volume) (self: uint64) (hits: Loan -> bool) (goal: uint32) (both: bool) : bool =
    let mutable wait = false
    for i = v.Loans.Count - 1 downto 0 do
        let x = v.Loans.[i]
        if hits x then
            if x.Level = LevelTwo then
                if both then
                    tellLender v x ToNone
                    v.Loans.RemoveAt i
            elif x.Lender.Serial <> self then
                if x.Breaking = 0u then
                    x.Breaking <- (if x.Level = LevelFilter then ToNone else goal)
                    tellLender v x x.Breaking
                wait <- true
    wait

/// The same in a transaction, which fails if it must wait. A break stays in
/// effect whatever becomes of the transaction: that costs its holder a cache only.
let private yieldTo (w: Work) (self: uint64) (hits: Loan -> bool) (goal: uint32) (both: bool) : unit =
    if not (failed w) && contest w.Vol self hits goal both then fail w BreakInProgress

/// Whether an oplock lets its holder keep the file open after its user closed it,
/// so that the names of the file matter.
let private cachesHandle (x: Loan) : bool = x.Level = LevelBatch || x.Level = LevelFilter

/// Before a change to the metadata which all streams of a file share.
let private yieldMeta (w: Work) (o: Open) : unit =
    yieldTo w o.Serial (fun x -> x.Lender.File = o.File) ToNone false

/// Before a change to the data of a stream.
let private yieldWrite (w: Work) (o: Open) : unit =
    yieldTo w o.Serial (fun x -> x.Lender.Stream = o.Stream) ToNone true

// ---------------------------------------------------------------------------
// Byte range locks held
// ---------------------------------------------------------------------------

/// Whether two ranges have a byte in common. An empty range lies between two
/// bytes, and meets only a range which holds both.
let private overlaps (a: uint64) (aSpan: uint64) (b: uint64) (bSpan: uint64) : bool =
    if aSpan = 0UL && bSpan = 0UL then false
    elif aSpan = 0UL then b < a && a <= b + (bSpan - 1UL)
    elif bSpan = 0UL then a < b && b <= a + (aSpan - 1UL)
    else a <= b + (bSpan - 1UL) && b <= a + (aSpan - 1UL)

let private meets (a: Range) (b: Range) : bool =
    a.LockStream = b.LockStream && overlaps a.From a.Span b.From b.Span

/// Whether a lock belongs to a file object, as used by one process under one key.
let private ownedBy (x: Range) (serial: uint64) (user: uint64) (key: uint32) : bool =
    x.LockOpen = serial && x.LockProcess = user && x.LockKey = key

/// Whether a lock held refuses another. As in NT, an owner may add a shared lock
/// to its own exclusive one, but nobody an exclusive lock to any other.
let private bars (held: Range) (want: Range) : bool =
    meets held want &&
    (want.Alone || (held.Alone && not (ownedBy held want.LockOpen want.LockProcess want.LockKey)))

let private anyLock (v: Volume) (test: Range -> bool) : bool =
    let mutable i = 0
    while i < v.Locks.Count && not (test v.Locks.[i]) do i <- i + 1
    i < v.Locks.Count

/// Whether a lock may be granted now, before = the number of tickets ahead of it.
/// It waits its turn behind those which conflict with it, so that a stream of
/// shared locks cannot starve an exclusive one. A process with a lock there already,
/// by the same file object and any key, does not queue: those ahead may be waiting
/// for that very lock.
let private grantable (v: Volume) (want: Range) (before: int) : bool =
    if anyLock v (fun held -> bars held want) then false
    elif anyLock v (fun held ->
            held.LockOpen = want.LockOpen && held.LockProcess = want.LockProcess && meets held want) then true
    else
        let mutable i = 0
        while i < before &&
              not (v.Tickets.[i].Sort = ForLock && not v.Tickets.[i].Done &&
                   meets v.Tickets.[i].Want want && (want.Alone || v.Tickets.[i].Want.Alone)) do i <- i + 1
        i >= before

/// Grant whatever locks have become possible on a stream, first come first served.
let private serveLocks (v: Volume) (stream: int64) : unit =
    for i = 0 to v.Tickets.Count - 1 do
        let x = v.Tickets.[i]
        if x.Sort = ForLock && not x.Done && x.Want.LockStream = stream && grantable v x.Want i then
            v.Locks.Add x.Want
            conclude x noReply

/// Refuse a transfer which a lock forbids. A shared lock stops all writes, even
/// its owner's. Access of the request is the caller's key, and Related its process.
let private checkLocks (w: Work) (o: Open) (r: Request) (offset: int64) (count: int64) (write: bool) : unit =
    if count > 0L then
        need w (not (anyLock w.Vol (fun held ->
            held.LockStream = o.Stream && overlaps held.From held.Span (uint64 offset) (uint64 count) &&
            (if held.Alone then not (ownedBy held o.Serial r.Related r.Access) else write)))) FileLockConflict

// ---------------------------------------------------------------------------
// Section pins held
// ---------------------------------------------------------------------------

let private anyPin (v: Volume) (test: Pin -> bool) : bool =
    let mutable i = 0
    while i < v.Pins.Count && not (test v.Pins.[i]) do i <- i + 1
    i < v.Pins.Count

let private streamPinned (v: Volume) (stream: int64) : bool = anyPin v (fun p -> p.Body.Stream = stream)
let private streamImaged (v: Volume) (stream: int64) : bool =
    anyPin v (fun p -> p.Body.Stream = stream && p.Kind = PinImage)
let private fileImaged (v: Volume) (file: int64) : bool = anyPin v (fun p -> p.Body.File = file && p.Kind = PinImage)

// ---------------------------------------------------------------------------
// Change notification
// ---------------------------------------------------------------------------

let private findWatch (v: Volume) (o: Open) : int =
    let mutable i = 0
    while i < v.Watches.Count && v.Watches.[i].Watcher.Serial <> o.Serial do i <- i + 1
    if i < v.Watches.Count then i else -1

let private heeds (x: Watch) (dir: int64) (mask: uint32) (deeper: bool) : bool =
    x.Watcher.File = dir && hasAny x.Filter mask && (x.Deep || not deeper)

/// Find who is to hear of each incident, and by what name. No request moves a
/// directory above an incident of its own, so the end of the transaction is as
/// good a time as any, and then only incidents which someone heeds cost much.
let private resolveIncidents (w: Work) : unit =
    let watches = w.Vol.Watches
    for i = 0 to w.Incidents.Count - 1 do
        let e = w.Incidents.[i]
        let chain = ResizeArray<int64>()
        let mutable at = e.Spot
        chain.Add at
        while not (failed w) && at <> CowFs.rootId do
            at <- parentOf w at
            chain.Add at
            need w (chain.Count <= MaxDepth) FileCorrupt
        // A directory is not told of changes to itself, but its parent is.
        let nearest = if e.Title.Length = 0 then 1 else 0
        let mutable highest = -1
        for level = nearest to chain.Count - 1 do
            for n = 0 to watches.Count - 1 do
                if heeds watches.[n] chain.[level] e.Mask (level > nearest) then highest <- level
        let mutable path = e.Title
        for level = 0 to highest do
            if level > 0 then
                let label = labelOf w [||] chain.[level] chain.[level - 1]
                path <- (if path.Length = 0 then label else Array.append label (prefixed 92uy path))
            if level >= nearest && not (failed w) then
                for n = 0 to watches.Count - 1 do
                    if heeds watches.[n] chain.[level] e.Mask (level > nearest) then
                        w.Notices.Add { Audience = watches.[n]; What = e.Action; Relative = path }

/// Bytes of changes kept for a client, in watches and in tickets not yet polled.
let private backlogOf (v: Volume) (party: uint64) : int =
    let mutable bytes = 0
    for i = 0 to v.Watches.Count - 1 do
        if v.Watches.[i].Watcher.Party = party then bytes <- bytes + v.Watches.[i].Queue.Length
    for i = 0 to v.Tickets.Count - 1 do
        if v.Tickets.[i].Waiter.Party = party then bytes <- bytes + v.Tickets.[i].Verdict.Data.Length
    bytes

let private addNotice (v: Volume) (n: Notice) : unit =
    let x = n.Audience
    if not x.Lost then
        let used = x.Queue.Length
        let at = (used + 3) &&& ~~~3
        let size = at + 12 + n.Relative.Length
        if size > x.Limit || backlogOf v x.Watcher.Party + (size - used) > MaxBacklog then
            x.Lost <- true
            x.Queue <- [||]
            x.Tail <- -1
        else
            let grown = Array.zeroCreate<byte> size
            Array.blit x.Queue 0 grown 0 used
            if x.Tail >= 0 then put32 grown x.Tail (uint32 (at - x.Tail))
            put32 grown (at + 4) n.What
            put32 grown (at + 8) (uint32 n.Relative.Length)
            Array.blit n.Relative 0 grown (at + 12) n.Relative.Length
            x.Queue <- grown
            x.Tail <- at

let private hasNews (x: Watch) : bool = x.Lost || x.Queue.Length > 0

/// Hand over all changes collected or, if they do not fit, only word of that.
let private takeNews (x: Watch) (room: int) : Reply =
    let data = x.Queue
    let fits = not x.Lost && data.Length <= room
    x.Queue <- [||]
    x.Tail <- -1
    x.Lost <- false
    if fits then { noReply with Information = uint32 data.Length; Data = data } else refuse NotifyEnumDir

let private publish (v: Volume) (notices: ResizeArray<Notice>) : unit =
    if notices.Count > 0 then
        for i = 0 to notices.Count - 1 do addNotice v notices.[i]
        for i = 0 to v.Tickets.Count - 1 do
            let x = v.Tickets.[i]
            if x.Sort = ForNotice && not x.Done then
                let n = findWatch v x.Waiter
                if n >= 0 && hasNews v.Watches.[n] then conclude x (takeNews v.Watches.[n] x.Room)

/// End the pending notifications of every open of a directory about to be deleted.
let private dismissWatchers (v: Volume) (dir: int64) : unit =
    for i = 0 to v.Tickets.Count - 1 do
        let x = v.Tickets.[i]
        if x.Sort = ForNotice && not x.Done && x.Waiter.File = dir then conclude x (refuse DeletePending)

/// Give up what a file object holds for as long as a handle to it is in use, and
/// end what it waits for. Harmless when repeated.
let private letGo (v: Volume) (o: Open) : unit =
    for i = v.Locks.Count - 1 downto 0 do
        if v.Locks.[i].LockOpen = o.Serial then v.Locks.RemoveAt i
    for i = v.Loans.Count - 1 downto 0 do
        if v.Loans.[i].Lender.Serial = o.Serial then v.Loans.RemoveAt i
    for i = v.Watches.Count - 1 downto 0 do
        if v.Watches.[i].Watcher.Serial = o.Serial then v.Watches.RemoveAt i
    for i = 0 to v.Tickets.Count - 1 do
        let x = v.Tickets.[i]
        if x.Waiter.Serial = o.Serial && not x.Done then
            conclude x
                (if x.Sort = ForLock then refuse Cancelled
                 elif x.Sort = ForNotice then refuse NotifyCleanup
                 else { noReply with Information = ToNone })
    serveLocks v o.Stream

// ---------------------------------------------------------------------------
// Running a transaction
// ---------------------------------------------------------------------------

/// Run body in one transaction. It commits only if nothing failed and alive
/// still holds at the end, and only then does anyone hear of its changes.
let private act (v: Volume) (alive: unit -> bool) (write: bool) (body: Work -> 'a) : Result<'a, uint32> =
    let trap : Trap = { Code = 0u }
    let notices = ResizeArray<Notice>()
    let now = if write then v.Clock () else 0UL
    let result =
        CowFs.atomic v.Cow write (fun (tx: CowFs.Tx) ->
            let w : Work =
                { Tx = tx; Now = now; Trap = trap; Vol = v; Incidents = ResizeArray<Incident>(); Notices = notices }
            let value = body w
            if trap.Code = 0u then resolveIncidents w
            if trap.Code = 0u && not (alive ()) then trap.Code <- VolumeDismounted
            if trap.Code = 0u then Ok value else Error VfsScope.Denied)
    match result with
    | Ok value ->
        publish v notices
        Ok value
    | Error e -> Error (if trap.Code <> 0u then trap.Code else scopeStatus e)

let private always () : bool = true

// ---------------------------------------------------------------------------
// Scopes
// ---------------------------------------------------------------------------

let private isScopeRoot (v: Volume) (dir: int64) : bool =
    let mutable i = 0
    while i < v.Bindings.Count && v.Bindings.[i].Root <> dir do i <- i + 1
    dir = CowFs.rootId || i < v.Bindings.Count

/// Whether dir is root or below it.
let private within (w: Work) (dir: int64) (root: int64) : bool =
    let mutable at = dir
    let mutable depth = 0
    while not (failed w) && at <> root && at <> CowFs.rootId do
        at <- parentOf w at
        depth <- depth + 1
        need w (depth <= MaxDepth) FileCorrupt
    not (failed w) && at = root

/// The nearest scope root at or above dir.
let private islandOf (w: Work) (v: Volume) (dir: int64) : int64 =
    let mutable at = dir
    let mutable depth = 0
    while not (failed w) && not (isScopeRoot v at) do
        at <- parentOf w at
        depth <- depth + 1
        need w (depth <= MaxDepth) FileCorrupt
    at

let private containsScopeRoot (w: Work) (v: Volume) (dir: int64) : bool =
    let mutable found = false
    for i = 0 to v.Bindings.Count - 1 do
        if not found && within w v.Bindings.[i].Root dir then found <- true
    found

let private sort (a: int64[]) : unit =
    let mutable gap = a.Length / 2
    while gap > 0 do
        for i = gap to a.Length - 1 do
            let x = a.[i]
            let mutable j = i
            while j >= gap && a.[j - gap] > x do
                a.[j] <- a.[j - gap]
                j <- j - gap
            a.[j] <- x
        gap <- gap / 2

/// Refuse a new scope if a file in it also has a link outside, by counting the
/// links inside of every file which has more than one.
let private requireSealed (w: Work) (root: int64) : unit =
    let folders = ResizeArray<int64>()
    let links = ResizeArray<int64>()
    folders.Add root
    while folders.Count > 0 && not (failed w) do
        let dir = folders.[folders.Count - 1]
        folders.RemoveAt (folders.Count - 1)
        let entries = entriesOf w dir
        for i = 0 to entries.Length - 1 do
            let info = entries.[i].Info
            if info.Directory then folders.Add info.Id
            elif info.Links > 1 then links.Add info.Id
    let ids = links.ToArray ()
    sort ids
    let mutable i = 0
    while i < ids.Length && not (failed w) do
        let first = i
        while i < ids.Length && ids.[i] = ids.[first] do i <- i + 1
        need w ((infoOf w ids.[first]).Links = i - first) AccessDenied

// ---------------------------------------------------------------------------
// Names
// ---------------------------------------------------------------------------

/// Where a path leads. Final is the stored spelling if the target exists, and
/// empty for a scope root reached by an empty path.
type private Place = {
    Above: int64
    Final: byte[]
    Found: bool
    Node: int64
    IsFolder: bool
    Trace: Hint[]
}

let private noPlace : Place =
    { Above = 0L; Final = [||]; Found = false; Node = 0L; IsFolder = false; Trace = [||] }

/// What an empty path names: the scope root, or the related file.
let private anchorOf (w: Work) (root: int64) (related: Open option) : Place =
    match related with
    | None ->
        { Above = parentOf w root; Final = [||]; Found = true; Node = root; IsFolder = true; Trace = [||] }
    | Some o ->
        need w o.Linked FileDeleted
        // Islands already keep every open file within its scope.
        if not (within w (if o.Folder then o.File else o.Parent) root) then fail w AccessDenied
        { Above = o.Parent; Final = o.Leaf; Found = true; Node = o.File; IsFolder = o.Folder; Trace = o.Trail }

/// Go up from a directory, but never above the scope of the client which set the
/// link that asks for it, nor above any other scope root.
let private climb (w: Work) (start: int64) (up: int) (origin: int64) : int64 =
    let mutable at = start
    let mutable left = up
    while left > 0 && not (failed w) do
        need w (at <> origin && not (isScopeRoot w.Vol at)) AccessDenied
        at <- parentOf w at
        left <- left - 1
    at

/// Where the reparse point at a place leads: a directory to go on from, and the
/// names to follow from there. The link must still be in the scope it was set in,
/// or its maker could send others to what it cannot reach itself. A target which
/// starts at the root of a scope wider than the caller's is out of its reach.
let private redirect (w: Work) (root: int64) (link: Place) (stored: byte[]) : Place * byte[][] =
    let target =
        if stored.Length < 8 then Error FileCorrupt else NtFileNames.parseReparse (Array.sub stored 8 (stored.Length - 8))
    match target with
    | Error _ ->
        fail w FileCorrupt
        (noPlace, [||])
    | Ok target ->
        let origin = int64 (get64 stored 0)
        let home = if link.IsFolder then parentOf w link.Node else link.Above
        need w (within w home origin) AccessDenied
        if target.Rooted then
            need w (within w origin root) AccessDenied
            need w (islandOf w w.Vol origin = islandOf w w.Vol home) AccessDenied
        let dir = climb w (if target.Rooted then origin else home) target.Up origin
        let above = parentOf w dir
        let name = if failed w || dir = root then [||] else labelOf w link.Trace above dir
        ({ Above = above; Final = name; Found = true; Node = dir; IsFolder = true; Trace = [||] }, target.Names)

// Which reparse points a path may pass.
[<Literal>]
let private FollowNone = 0 // any is an error
[<Literal>]
let private FollowInner = 1 // all but the last component
[<Literal>]
let private FollowAll = 2

let private locate (w: Work) (root: int64) (anchor: Place) (parts: byte[][]) (follow: int) : Place =
    let trace = ResizeArray<Hint>()
    for i = 0 to anchor.Trace.Length - 1 do trace.Add anchor.Trace.[i]
    let mutable here = anchor
    let mutable names = parts
    let mutable at = 0
    // The names before this index come from links, and must not enter another scope.
    let mutable guarded = 0
    let mutable hops = 0
    let mutable walking = not (failed w)
    while walking do
        let more = at < names.Length
        let link = if more || follow <> FollowInner then getMeta w here.Node ReparseTag else [||]
        if link.Length > 0 then
            hops <- hops + 1
            need w (follow <> FollowNone) AccessDenied
            need w (hops <= MaxHops) ReparseNotResolved
            if not (failed w) then
                let (next, inserted) = redirect w root { here with Trace = trace.ToArray () } link
                here <- next
                names <- Array.append inserted (Array.sub names at (names.Length - at))
                guarded <- inserted.Length + (if guarded > at then guarded - at else 0)
                at <- 0
        elif not more then walking <- false
        elif not here.IsFolder then fail w (if at = 0 && hops = 0 then InvalidParameter else ObjectPathNotFound)
        else
            if here.Final.Length > 0 then trace.Add { Dir = here.Node; Label = here.Final }
            let dir = here.Node
            match lookup w dir names.[at] with
            | Some entry ->
                need w (at >= guarded || not (isScopeRoot w.Vol entry.Info.Id)) AccessDenied
                here <-
                    { Above = dir; Final = entry.Name; Found = true; Node = entry.Info.Id
                      IsFolder = entry.Info.Directory; Trace = [||] }
            | None when at = names.Length - 1 ->
                here <- { Above = dir; Final = names.[at]; Found = false; Node = 0L; IsFolder = false; Trace = [||] }
                walking <- false
            | None -> fail w ObjectPathNotFound
            at <- at + 1
        if failed w then walking <- false
    if failed w then noPlace else { here with Trace = trace.ToArray () }

let private pathWithin (w: Work) (root: int64) (o: Open) : byte[] =
    let parts = ResizeArray<byte[]>()
    let mutable size = 0
    if o.File <> root then
        let mutable at = o.Parent
        parts.Add (prefixed 92uy o.Leaf)
        while not (failed w) && at <> root do
            // Above the scope there is nothing to tell.
            need w (at <> CowFs.rootId) AccessDenied
            need w (parts.Count <= MaxDepth) FileCorrupt
            let up = parentOf w at
            if not (failed w) then parts.Add (prefixed 92uy (labelOf w o.Trail up at))
            at <- up
    else parts.Add (prefixed 92uy [||])
    let suffix = if o.Named then prefixed 58uy o.StreamLeaf else [||]
    for i = 0 to parts.Count - 1 do size <- size + parts.[i].Length
    let path = Array.zeroCreate<byte> (size + suffix.Length)
    let mutable used = 0
    for i = parts.Count - 1 downto 0 do
        Array.blit parts.[i] 0 path used parts.[i].Length
        used <- used + parts.[i].Length
    Array.blit suffix 0 path used suffix.Length
    path

/// Full name from the scope root. A deleted file keeps its last name for as long
/// as the directory which held it exists, and then has none.
let private fullName (w: Work) (root: int64) (o: Open) : byte[] =
    if o.Linked then pathWithin w root o
    elif failed w then [||]
    else
        let probe : Work = { w with Trap = { Code = 0u } }
        let path = pathWithin probe root o
        if failed probe then [||] else path

// ---------------------------------------------------------------------------
// Open
// ---------------------------------------------------------------------------

/// Expand generic rights. MaximumAllowed stays, for the caller to resolve.
let private expandAccess (access: uint32) : uint32 =
    let generic (bit: uint32) (rights: uint32) : uint32 = if hasAny access bit then rights else 0u
    (access &&& 0x0FFFFFFFu) |||
    generic 0x80000000u 0x00120089u |||
    generic 0x40000000u 0x00120116u |||
    generic 0x20000000u 0x001200A0u |||
    generic 0x10000000u AllRights

/// The most rights a client can have to a target. folder is whether that is a
/// directory itself, not a stream of one: only there does Execute mean traverse.
let private ceilingOf (b: Binding) (folder: bool) : uint32 =
    if folder && b.Traverse then b.Ceiling ||| Execute else b.Ceiling

/// The checks of an open which need nothing but the request: a status, or 0. The
/// target is not known yet, so ceiling is that of a directory, and planNew and
/// planExisting check again.
let private checkOpen (r: Request) (path: NtFileNames.Path) (access: uint32) (ceiling: uint32) : uint32 =
    let rights = access &&& ~~~MaximumAllowed
    let options = r.Options
    let folder = hasAny options DirectoryFile
    let creates = r.Disposition <> OpenOnly && not r.Flag
    if hasAny options (~~~KnownOptions) || hasAny r.Share (~~~ShareAll) || r.Disposition > OverwriteIf then
        InvalidParameter
    elif hasAny options (~~~SupportedOptions) then NotSupported
    elif folder && hasAny options NonDirectoryFile then InvalidParameter
    elif folder && hasAny options (~~~DirectoryOptions) then InvalidParameter
    elif folder && (r.Disposition = Supersede || r.Disposition >= Overwrite) then InvalidParameter
    elif hasAll options (SyncAlert ||| SyncNonAlert) then InvalidParameter
    elif hasAny options (SyncAlert ||| SyncNonAlert) && not (hasAny access (Synchronize ||| MaximumAllowed)) then
        InvalidParameter
    elif hasAny options DeleteOnClose && (r.Flag || not (hasAny rights Delete)) then InvalidParameter
    // Append-only access cannot keep unbuffered writes aligned.
    elif hasAny options NoBuffering && (rights &&& (WriteData ||| AppendData)) = AppendData then InvalidParameter
    elif creates && hasAny r.Attributes (~~~KnownAttributes) then InvalidParameter
    elif creates && hasAny r.Attributes UnsupportedAttributes then NotSupported
    elif r.Flag && (path.Parts.Length = 0 || path.ExplicitStream) then ObjectNameInvalid
    elif r.Data.Length > 0 && path.Stream.Length > 0 then InvalidParameter
    elif r.Data.Length > 0 && hasAny options NoEaKnowledge then AccessDenied
    elif access = 0u then AccessDenied
    elif hasAny rights SystemSecurity then PrivilegeNotHeld
    elif hasAny rights (~~~ceiling) then AccessDenied
    else 0u

/// What an open will publish once it has committed.
type private Plan = {
    Where: Place
    StreamId: int64
    Gained: uint32
    Outcome: uint32
    Wiped: bool // the default stream was replaced, so all named ones are gone
    Stalled: bool // open, but an oplock break is still to be acknowledged
    Detail: Reply
}

let private noPlan : Plan =
    { Where = noPlace; StreamId = 0L; Gained = 0u; Outcome = 0u; Wiped = false; Stalled = false; Detail = noReply }

let private planNew (w: Work) (v: Volume) (b: Binding) (r: Request) (path: NtFileNames.Path)
                    (eas: byte[]) (access: uint32) (place: Place) : Plan =
    let folder = hasAny r.Options DirectoryFile
    let ceiling = ceilingOf b folder
    need w (r.Disposition <> OpenOnly && r.Disposition <> Overwrite) ObjectNameNotFound
    need w (hasAll ceiling (access &&& ~~~MaximumAllowed)) AccessDenied
    need w (folder || not path.Trailing) ObjectNameInvalid
    need w (not (folder && path.ExplicitStream)) NotADirectory
    need w (not (folder && hasAny r.Attributes AttrTemporary)) InvalidParameter
    need w (not (hasAny r.Options DeleteOnClose && hasAny r.Attributes AttrReadOnly)) CannotDelete
    need w (hasAny b.Ceiling (if folder then AppendData else WriteData)) AccessDenied
    need w (not (folderDoomed v place.Above)) DeletePending
    let file = createObject w place.Above place.Final folder
    setBasic w file (newBasic w (if folder then r.Attributes else r.Attributes ||| AttrArchive))
    if eas.Length > 0 then setMeta w file EaTag eas
    noteName w place.Above place.Final Added folder
    touchFolder w place.Above
    let stream = if path.Stream.Length > 0 then createStream w file path.Stream else file
    if stream <> file then noteStream w place.Above place.Final path.Stream AddedStream OnStreamName
    { Where = { place with Found = true; Node = file; IsFolder = folder }
      StreamId = stream
      // Even a read-only file is fully open to its creator.
      Gained = (if hasAny access MaximumAllowed then ceiling else access)
      Outcome = Created
      Wiped = false
      Stalled = false
      Detail = describe w file stream }

let private planExisting (w: Work) (v: Volume) (b: Binding) (r: Request) (path: NtFileNames.Path)
                         (eas: byte[]) (access: uint32) (place: Place) : Plan =
    let file = place.Node
    let named = path.Stream.Length > 0
    // An open of the parent ignores what the request says about its target.
    let disposition = if r.Flag then OpenOnly else r.Disposition
    let options = if r.Flag then r.Options &&& ~~~(DirectoryFile ||| NonDirectoryFile) else r.Options
    let destructive = disposition = Supersede || disposition = Overwrite || disposition = OverwriteIf
    let ceiling = ceilingOf b (place.IsFolder && not named)
    need w (hasAll ceiling (access &&& ~~~MaximumAllowed)) AccessDenied
    need w (not (linkDoomed v file place.IsFolder place.Above place.Final)) DeletePending

    let found = if named then findStream w file path.Stream else file
    let creating = (found = 0L)
    let wipe = destructive && not creating
    need w (creating || not named || not (streamDoomed v found)) DeletePending
    need w (creating || disposition <> Create) ObjectNameCollision
    if creating then need w (disposition <> OpenOnly && disposition <> Overwrite) ObjectNameNotFound

    if path.ExplicitStream then
        need w (not (hasAny options DirectoryFile)) NotADirectory
        need w (named || not place.IsFolder) FileIsADirectory
    elif place.IsFolder then
        need w (not (hasAny options NonDirectoryFile)) FileIsADirectory
        need w (not destructive) ObjectNameCollision
    else
        need w (not (hasAny options DirectoryFile)) NotADirectory
        need w (r.Flag || not path.Trailing) ObjectNameInvalid

    let basic = getBasic w file
    let locked = hasAny basic.Attr AttrReadOnly && not place.IsFolder
    let writes = WriteData ||| AppendData
    need w (not (locked && (wipe || creating || hasAny access writes))) AccessDenied
    if hasAny options DeleteOnClose then
        need w (not (hasAny basic.Attr AttrReadOnly)) CannotDelete
        need w (named || not place.IsFolder || not (isScopeRoot v file)) CannotDelete
        need w (not (if named then streamImaged v found else fileImaged v file)) CannotDelete
    if wipe then
        need w (not (streamPinned v found) && (named || not (fileImaged v file))) UserMappedFile
    if wipe && not named then
        // The caller must know that it replaces a hidden or system file.
        need w (hasAll r.Attributes (basic.Attr &&& (AttrHidden ||| AttrSystem))) AccessDenied

    // Replacing contents takes rights which the new handle need not ask for.
    let replacing =
        (if wipe || creating then WriteData else 0u) |||
        (if wipe && not named then WriteEa ||| WriteAttributes else 0u) |||
        (if wipe && disposition = Supersede then Delete else 0u)
    need w (hasAll b.Ceiling replacing) AccessDenied
    if hasAny options NoEaKnowledge && not (wipe && not named) then
        need w (not (NtFileNames.needsEa (getMeta w file EaTag))) AccessDenied

    let imaged = streamImaged v found
    let gained =
        if not (hasAny access MaximumAllowed) then access
        elif locked || imaged then ceiling &&& ~~~writes
        else ceiling
    // A running image must not change.
    need w (not (imaged && hasAny gained writes)) SharingViolation
    // Like NT, count a supersede as a delete and an overwrite as a write.
    let added =
        if not wipe then 0u
        elif disposition = Supersede then Delete
        else WriteData

    // An open for attributes alone breaks no oplock, and one to read no filter
    // oplock. The holder of a batch or filter oplock may have the file open only
    // for its cache, so it gets to close it before sharing is checked.
    let quiet = ReadAttributes ||| WriteAttributes ||| Synchronize
    let calm = quiet ||| ReadData ||| ReadEa ||| Execute ||| ReadControl
    let loud = wipe || hasAny (gained ||| added) (~~~quiet)
    let hits (x: Loan) : bool =
        loud &&
        (if wipe && not named then x.Lender.File = file else x.Lender.Stream = found) &&
        (x.Level <> LevelFilter || wipe || hasAny (gained ||| added) (~~~calm))
    let goal = if wipe then ToNone else ToLevelTwo
    // Replacing the data would destroy what the holder has yet to write back.
    let patient = wipe || not (hasAny r.Options CompleteIfOplocked)
    let early = not (failed w) && contest v 0UL (fun x -> cachesHandle x && hits x) goal false
    if early && patient then fail w BreakInProgress
    need w (not (clashes v 0UL file found (usesOf (gained ||| added)) r.Share)) SharingViolation
    if wipe && not named then
        need w (not (anyOpen v (fun o ->
            active o && o.File = file && o.Named && o.StreamLinked && o.Uses <> 0u &&
            not (hasAny o.Sharing ShareDelete)))) SharingViolation
    let late = not (failed w) && contest v 0UL (fun x -> not (cachesHandle x) && hits x) goal wipe
    if late && patient then fail w BreakInProgress

    let stream = if creating then createStream w file path.Stream else found
    if creating then
        touch w file 0u
        noteStream w place.Above place.Final path.Stream AddedStream OnStreamName
    if wipe then
        // New data starts out neither sparse nor as a link.
        resizeStream w stream 0L
        invalidateCachedRange v stream 0L 0x7FFFFFFFFFFFFFFFL
        if named then
            let attr = if place.IsFolder then basic.Attr else basic.Attr ||| AttrArchive
            setBasic w file { basic with Attr = attr; Wrote = w.Now; Changed = w.Now }
            markStream w file stream false
            reserve w file stream 0UL
            noteStream w place.Above place.Final path.Stream ModifiedStream (OnStreamSize ||| OnStreamWrite)
        else
            let streams = streamsOf w file
            for i = 0 to streams.Length - 1 do
                if streams.[i].Id <> file then
                    unlinkStream w file streams.[i].Name
                    noteStream w place.Above place.Final streams.[i].Name RemovedStream OnStreamName
            setMeta w file EaTag eas
            setMeta w file SparseTag [||]
            setMeta w file ReserveTag [||]
            setMeta w file ReparseTag [||]
            let fresh = newBasic w (r.Attributes ||| AttrArchive)
            // A supersede makes a new file. An overwrite keeps the old one's
            // creation time and adds to its attributes.
            setBasic w file
                (if disposition = Supersede then fresh
                 else { fresh with Attr = fresh.Attr ||| (basic.Attr &&& StoredAttributes); Born = basic.Born })
            note w place.Above place.Final Modified (OnAttributes ||| OnSize ||| OnLastWrite)
    { Where = place
      StreamId = stream
      Gained = gained
      Outcome =
        (if creating then Created
         elif not wipe then Opened
         elif disposition = Supersede then Superseded
         else Overwritten)
      Wiped = wipe && not named
      Stalled = (early || late)
      Detail = describe w file stream }

let private planOpen (w: Work) (v: Volume) (b: Binding) (r: Request) (path: NtFileNames.Path)
                     (related: Open option) (eas: byte[]) (access: uint32) : Plan =
    let anchor = anchorOf w b.Root related
    // A target is about to be replaced or named, so a link there counts as itself.
    let follow = if r.Flag || hasAny r.Options OpenReparsePoint then FollowInner else FollowAll
    let target = locate w b.Root anchor path.Parts follow
    if failed w then noPlan
    elif r.Flag then
        // SL_OPEN_TARGET_DIRECTORY: open the parent, and say if the target exists.
        let parent = locate w b.Root anchor (Array.sub path.Parts 0 (path.Parts.Length - 1)) FollowAll
        let plan = planExisting w v b r path eas access parent
        { plan with Outcome = (if target.Found then Exists else DoesNotExist) }
    elif target.Found then planExisting w v b r path eas access target
    else planNew w v b r path eas access target

let private addToken (v: Volume) (b: Binding) (o: Open) (rights: uint32) : uint64 =
    let token : Token = { Value = nextSerial v; Rights = rights; Target = o; Cleaned = false }
    b.Tokens.Add token
    token.Value

let private publishOpen (v: Volume) (b: Binding) (r: Request) (streamName: byte[]) (plan: Plan) : Reply =
    let file = plan.Where.Node
    if plan.Wiped then
        eachOpen v (fun o ->
            if o.File = file && o.Named then
                o.StreamLinked <- false
                o.StreamDoomed <- false)
    let o : Open =
        { Serial = nextSerial v; Party = b.Stamp; File = file; Stream = plan.StreamId
          Folder = plan.Where.IsFolder; Named = (plan.StreamId <> file); StreamLeaf = streamName
          Uses = usesOf plan.Gained; Sharing = r.Share
          OnClose = hasAny r.Options DeleteOnClose; Trail = plan.Where.Trace
          Parent = plan.Where.Above; Leaf = plan.Where.Final
          Linked = true; StreamLinked = true; LinkDoomed = false; StreamDoomed = false
          Frozen = 0u; Users = 1; Refs = 1
          Listing = [||]; Listed = false }
    CowFs.retain v.Cow o.File
    if o.Named then CowFs.retain v.Cow o.Stream
    v.Opens.Add o
    { plan.Detail with
        Status = (if plan.Stalled then BreakInProgress else 0u)
        Handle = addToken v b o plan.Gained
        Information = plan.Outcome }

let private openFile (v: Volume) (b: Binding) (r: Request) : Reply =
    match NtFileNames.parse r.Name with
    | Error status -> refuse status
    | Ok path ->
        let access = expandAccess r.Access
        let status = checkOpen r path access (ceilingOf b true)
        if status <> 0u then refuse status
        elif b.Tokens.Count >= MaxHandles then refuse TooManyOpenedFiles
        elif r.Related <> 0UL && path.Absolute then refuse InvalidParameter
        else
            match findRelated b r.Related, NtFileNames.mergeEa [||] r.Data with
            | Error status, _ -> refuse status
            | _, Error status -> refuse status
            | Ok related, Ok eas ->
                // An open which can only succeed on an existing file changes nothing.
                let write = r.Disposition <> OpenOnly && not r.Flag
                match act v (fun () -> alive b) write (fun w -> planOpen w v b r path related eas access) with
                | Error status -> refuse status
                | Ok plan -> publishOpen v b r (if r.Flag then [||] else path.Stream) plan

// ---------------------------------------------------------------------------
// Data
// ---------------------------------------------------------------------------

let private isFolderOpen (o: Open) : bool = o.Folder && not o.Named

/// Read as the request says, once check has passed. Size is the end of the stream,
/// even if there is nothing to read because the request starts beyond it.
let private fetch (v: Volume) (b: Binding) (o: Open) (r: Request) (check: Work -> unit) : Reply =
    if r.Length < 0 || r.Offset > MaxOffset then refuse InvalidParameter
    else
        answer (act v (fun () -> alive b) false (fun w ->
            check w
            let size = streamSize w o.File o.Stream
            let offset = int64 r.Offset
            let ended = r.Length > 0 && offset >= size
            let data =
                if failed w || r.Length = 0 || ended then [||]
                else
                    let left = size - offset
                    let count = if left < int64 r.Length then int left else r.Length
                    take w [||] (CowFs.readStream w.Tx o.Stream offset count)
            { noReply with
                Status = (if ended then EndOfFile else 0u)
                Information = uint32 data.Length
                Size = uint64 size
                Data = data }))

let private readData (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if isFolderOpen o then refuse InvalidDeviceRequest
    elif not (hasAny t.Rights ReadData) then refuse AccessDenied
    else
        fetch v b o r (fun w ->
            yieldTo w o.Serial (fun x -> x.Lender.Stream = o.Stream && x.Level <> LevelFilter) ToLevelTwo false
            checkLocks w o r (int64 r.Offset) (int64 r.Length) false)

let private writeData (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    let count = r.Data.Length
    // Append access alone writes at the end, whatever the offset.
    let atEnd = r.Flag || r.Offset = MinusOne || not (hasAny t.Rights WriteData)
    if isFolderOpen o then refuse InvalidDeviceRequest
    elif not (hasAny t.Rights (WriteData ||| AppendData)) then refuse AccessDenied
    elif not atEnd && r.Offset > MaxOffset then refuse InvalidParameter
    else
        answer (act v (fun () -> alive b) (count > 0) (fun w ->
            let size = streamSize w o.File o.Stream
            let offset = if atEnd then size else int64 r.Offset
            need w (offset <= int64 MaxOffset - int64 count) InvalidParameter
            if count > 0 then
                need w (not (streamImaged v o.Stream)) UserMappedFile
                yieldWrite w o
                checkLocks w o r offset (int64 count) true
            if count > 0 && not (failed w) then
                take w () (CowFs.writeStream w.Tx o.Stream offset r.Data)
                invalidateCachedRange v o.Stream offset (offset + int64 count)
                touchData w o (offset + int64 count > size)
            let finish = if count = 0 || failed w then size else offset + int64 count
            let after = if finish > size then finish else size
            { noReply with Information = uint32 count; Size = uint64 after }))

let private setEnd (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if isFolderOpen o || r.Offset > MaxOffset then refuse InvalidParameter
    elif not (hasAny t.Rights WriteData) then refuse AccessDenied
    else
        answer (act v (fun () -> alive b) true (fun w ->
            let size = int64 r.Offset
            let old = streamSize w o.File o.Stream
            // Pages of a section may not go away while it lasts.
            need w (size >= old || not (streamPinned v o.Stream)) UserMappedFile
            need w (size = old || not (streamImaged v o.Stream)) UserMappedFile
            yieldWrite w o
            resizeStream w o.Stream size
            invalidateCachedRange v o.Stream (if size < old then size else old) 0x7FFFFFFFFFFFFFFFL
            // Truncation also gives up what was preallocated.
            if size < old then reserve w o.File o.Stream 0UL
            touchData w o (size <> old)
            { noReply with Size = uint64 size }))

/// Set the allocation of a stream to Offset bytes, rounded up to whole clusters.
/// Only if that is below the end of the stream does it truncate. A larger one is
/// recorded, not stored: it promises no space, but may not exceed what is free.
/// A sparse stream has no use for it, as its holes stay holes.
let private setAllocation (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    let room =
        if r.Offset > MaxOffset then MinusOne
        else (r.Offset + (ClusterBytes - 1UL)) / ClusterBytes * ClusterBytes
    if isFolderOpen o || room > MaxOffset then refuse InvalidParameter
    elif not (hasAny t.Rights WriteData) then refuse AccessDenied
    else
        // If this fails, so will the transaction.
        let free =
            match CowFs.space v.Cow with
            | Ok (_, pages) -> uint64 pages * ClusterBytes
            | Error _ -> 0UL
        answer (act v (fun () -> alive b) true (fun w ->
            let size = streamSize w o.File o.Stream
            let old = if isSparse w o.File o.Stream then room else allocationOf w o.File o.Stream size
            let cut = room < uint64 size
            let changed = cut || room <> old
            // Sections end with the stream, so only truncation can hurt one.
            need w (not cut || not (streamPinned v o.Stream)) UserMappedFile
            need w (not changed || not (streamImaged v o.Stream)) UserMappedFile
            need w (room <= old || room - old <= free) DiskFull
            yieldWrite w o
            if cut then
                resizeStream w o.Stream (int64 room)
                invalidateCachedRange v o.Stream (int64 room) 0x7FFFFFFFFFFFFFFFL
            if changed then
                reserve w o.File o.Stream (if room > clustersOf (uint64 size) then room else 0UL)
                if cut then touchData w o true else touch w o.File o.Frozen
            { noReply with Size = (if cut then room else uint64 size) }))

let private flush (v: Volume) (t: Token) : Reply =
    if not (hasAny t.Rights (WriteData ||| AppendData)) then refuse AccessDenied
    else
        match CowFs.flush v.Cow with
        | Ok () -> noReply
        | Error e -> refuse (scopeStatus e)

// ---------------------------------------------------------------------------
// Metadata
// ---------------------------------------------------------------------------

/// Attributes and times are zero, which no real file has, unless the handle may
/// read them. NT needs no right to learn the rest.
let private query (v: Volume) (b: Binding) (t: Token) : Reply =
    let o = t.Target
    answer (act v (fun () -> alive b) false (fun w ->
        let detail = describe w o.File o.Stream
        let full =
            { detail with
                Pending = (o.LinkDoomed || o.StreamDoomed)
                Name = fullName w b.Root o }
        if hasAny t.Rights ReadAttributes then full
        else { full with Attributes = 0u; Creation = 0UL; LastAccess = 0UL; LastWrite = 0UL; Change = 0UL }))

/// A time field is a time, 0 to leave it alone, -1 to also stop this file object
/// from updating it, or -2 to let it do so again.
let private validTime (value: uint64) : bool = value <= MaxOffset || value >= MinusTwo

let private setTime (value: uint64) (old: uint64) : uint64 =
    if value = 0UL || value >= MinusTwo then old else value

// Like NTFS, do not overwrite a time which this file object has set itself.
let private freeze (value: uint64) (bit: uint32) (frozen: uint32) : uint32 =
    if value = 0UL then frozen
    elif value = MinusTwo then frozen &&& ~~~bit
    else frozen ||| bit

let private setBasicInfo (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if not (hasAny t.Rights WriteAttributes) then refuse AccessDenied
    elif not (validTime r.Creation && validTime r.LastAccess && validTime r.LastWrite && validTime r.Change)
         || hasAny r.Attributes (~~~KnownAttributes)
         || (hasAny r.Attributes AttrDirectory && not o.Folder)
         || (hasAny r.Attributes AttrTemporary && o.Folder) then refuse InvalidParameter
    // Clients set what they have queried, so ignore the derived ones, as NT does.
    elif hasAny r.Attributes (UnsupportedAttributes &&& ~~~DerivedAttributes) then refuse NotSupported
    else
        let frozen =
            freeze r.Change FreezeChange
                (freeze r.LastWrite FreezeWrite
                    (freeze r.LastAccess FreezeAccess o.Frozen))
        let result =
            act v (fun () -> alive b) true (fun w ->
                yieldMeta w o
                let old = getBasic w o.File
                let attr =
                    if r.Attributes = 0u then old.Attr
                    else (r.Attributes &&& StoredAttributes) ||| (old.Attr &&& DerivedAttributes)
                let born = setTime r.Creation old.Born
                let used = setTime r.LastAccess old.Used
                let wrote = setTime r.LastWrite old.Wrote
                let edited = attr <> old.Attr || born <> old.Born || used <> old.Used || wrote <> old.Wrote
                let changed =
                    if edited && not (hasAny frozen FreezeChange) then w.Now else setTime r.Change old.Changed
                setBasic w o.File { Attr = attr; Born = born; Used = used; Wrote = wrote; Changed = changed }
                noteOpen w o
                    ((if attr <> old.Attr then OnAttributes else 0u) |||
                     (if born <> old.Born then OnCreation else 0u) |||
                     (if used <> old.Used then OnLastAccess else 0u) |||
                     (if wrote <> old.Wrote then OnLastWrite else 0u))
                noReply)
        match result with
        | Error status -> refuse status
        | Ok reply ->
            o.Frozen <- frozen
            reply

let private get32 (b: byte[]) (at: int) : int =
    int b.[at] ||| (int b.[at + 1] <<< 8) ||| (int b.[at + 2] <<< 16) ||| (int b.[at + 3] <<< 24)

/// The longest run of whole entries at the start of a valid EA list which fits.
let private fitEas (data: byte[]) (capacity: int) : byte[] =
    let mutable last = -1
    let mutable used = 0
    let mutable at = 0
    let mutable more = data.Length > 0
    while more do
        // Header, name, its NUL, and value.
        let finish = at + 9 + int data.[at + 5] + int data.[at + 6] + (int data.[at + 7] <<< 8)
        if finish > capacity then more <- false
        else
            last <- at
            used <- finish
            let next = get32 data at
            if next = 0 then more <- false else at <- at + next
    if last < 0 && used = data.Length then data
    else
        let result = Array.sub data 0 used
        if last >= 0 then
            for i = 0 to 3 do result.[last + i] <- 0uy
        result

let private queryEa (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if o.Named || r.Length < 0 then refuse InvalidParameter
    elif not (hasAny t.Rights ReadEa) then refuse AccessDenied
    // A list of names to select is not part of this protocol.
    elif r.Data.Length > 0 then refuse NotSupported
    else
        match act v (fun () -> alive b) false (fun w -> getMeta w o.File EaTag) with
        | Error status -> refuse status
        | Ok stored ->
            // Merging nothing validates the stored list.
            match NtFileNames.mergeEa stored [||] with
            | Error status -> refuse status
            | Ok eas when eas.Length = 0 -> refuse NoEasOnFile
            | Ok eas ->
                let data = fitEas eas r.Length
                if data.Length = 0 then refuse BufferTooSmall
                else
                    { noReply with
                        Status = (if data.Length < eas.Length then BufferOverflow else 0u)
                        Information = uint32 data.Length
                        Data = data }

let private setEa (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if o.Named then refuse InvalidParameter
    elif not (hasAny t.Rights WriteEa) then refuse AccessDenied
    else
        answer (act v (fun () -> alive b) true (fun w ->
            yieldMeta w o
            let current = getMeta w o.File EaTag
            match NtFileNames.mergeEa current r.Data with
            | Error status -> fail w status
            | Ok merged ->
                setMeta w o.File EaTag merged
                touch w o.File o.Frozen
                noteOpen w o OnEa
            noReply))

// ---------------------------------------------------------------------------
// Links
// ---------------------------------------------------------------------------

/// Set or cancel deletion of what the handle opened: its link, or its stream.
let private setDisposition (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if not (hasAny t.Rights Delete) then refuse AccessDenied
    elif not o.Linked || not o.StreamLinked then refuse FileDeleted
    else
        let result =
            act v (fun () -> alive b) false (fun w ->
                if r.Flag then
                    need w (not (hasAny (getBasic w o.File).Attr AttrReadOnly)) CannotDelete
                    need w (not (if o.Named then streamImaged v o.Stream else fileImaged v o.File)) CannotDelete
                    if isFolderOpen o then
                        need w (not (isScopeRoot v o.File)) CannotDelete
                        need w ((entriesOf w o.File).Length = 0) DirectoryNotEmpty
                { noReply with Pending = r.Flag })
        match result with
        | Error status -> refuse status
        | Ok reply ->
            let parent = o.Parent
            let leaf = o.Leaf
            eachOpen v (fun other ->
                if active other then
                    if o.Named then
                        (if other.Stream = o.Stream then other.StreamDoomed <- r.Flag)
                    elif onLink other o.File o.Folder parent leaf then other.LinkDoomed <- r.Flag)
            if r.Flag && isFolderOpen o then dismissWatchers v o.File
            reply

/// Where the target of a rename or new link starts from. A bare name, with no
/// backslash and no related directory, stays in the directory which holds the
/// source now, whoever may have moved it since it was opened. Any other path
/// starts from the related directory or the scope root.
let private targetAnchor (w: Work) (b: Binding) (o: Open) (path: NtFileNames.Path) (related: Open option) : Place =
    if related.IsNone && not path.Absolute && not path.Trailing && path.Parts.Length = 1 then
        // Islands already keep every open file within its scope.
        need w (within w o.Parent b.Root) AccessDenied
        { Above = 0L; Final = [||]; Found = true; Node = o.Parent; IsFolder = true; Trace = [||] }
    else anchorOf w b.Root related

/// Find where a rename or new link goes, and check that it may go there. A link
/// found there is itself replaced.
let private destination (w: Work) (v: Volume) (b: Binding) (o: Open) (path: NtFileNames.Path) (related: Open option) : Place =
    let place = locate w b.Root (targetAnchor w b o path related) path.Parts FollowInner
    need w (o.Folder || not path.Trailing) ObjectNameInvalid
    need w (hasAny b.Ceiling (if o.Folder then AppendData else WriteData)) AccessDenied
    need w (not (folderDoomed v place.Above)) DeletePending
    if not (failed w) then need w (islandOf w v o.Parent = islandOf w v place.Above) NotSameDevice
    place

/// Unlink the file which a rename or new link replaces. This is a delete, so
/// every open of the file must share that. Those opens keep the old contents.
let private evict (w: Work) (v: Volume) (b: Binding) (o: Open) (r: Request) (place: Place) : unit =
    need w r.Flag ObjectNameCollision
    need w (not place.IsFolder) AccessDenied
    need w (hasAny b.Ceiling (Delete ||| DeleteChild)) AccessDenied
    need w (not (linkDoomed v place.Node false place.Above place.Final)) DeletePending
    need w (not (hasAny (getBasic w place.Node).Attr AttrReadOnly)) AccessDenied
    need w (not (fileImaged v place.Node)) AccessDenied
    yieldTo w o.Serial (fun x -> x.Lender.File = place.Node) ToNone false
    need w (not (clashes v o.Serial place.Node place.Node ShareDelete ShareAll)) SharingViolation
    let links = (infoOf w place.Node).Links
    unlinkEntry w place.Above place.Final
    noteName w place.Above place.Final Removed false
    if links > 1 then touch w place.Node 0u

/// The checks of a rename or link which need no transaction: a target, or a status.
let private checkTarget (b: Binding) (o: Open) (r: Request) : Result<NtFileNames.Path * Open option, uint32> =
    match NtFileNames.parse r.Name with
    | Error status -> Error status
    // Streams cannot be linked, and only renameStream renames them.
    | Ok path when path.ExplicitStream -> Error NotSupported
    | Ok _ when o.Named -> Error InvalidParameter
    | Ok path when path.Parts.Length = 0 -> Error ObjectNameInvalid
    | Ok path when r.Related <> 0UL && path.Absolute -> Error InvalidParameter
    | Ok _ when not o.Linked -> Error FileDeleted
    | Ok _ when o.LinkDoomed -> Error DeletePending
    | Ok path ->
        match findRelated b r.Related with
        | Error status -> Error status
        | Ok related -> Ok (path, related)

/// Rename a named stream within its file. The target is only ever ":name" or
/// ":name:$DATA": no path, and not the default stream. Every link of the file
/// shows the new name. Opens of a replaced stream keep its old contents.
let private renameStream (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    match NtFileNames.parse r.Name with
    | Error status -> refuse status
    | Ok path when r.Related <> 0UL || path.Absolute || path.Parts.Length > 0 || path.Stream.Length = 0 ->
        refuse InvalidParameter
    | Ok _ when not o.Linked || not o.StreamLinked -> refuse FileDeleted
    | Ok _ when o.LinkDoomed || o.StreamDoomed -> refuse DeletePending
    | Ok path ->
        let result =
            act v (fun () -> alive b) true (fun w ->
                // As for creating a stream.
                need w (hasAny b.Ceiling WriteData) AccessDenied
                let found = findStream w o.File path.Stream
                // Onto itself, a rename changes only the spelling.
                let replaces = found <> 0L && found <> o.Stream
                if replaces then
                    need w r.Flag ObjectNameCollision
                    need w (not (streamDoomed v found)) DeletePending
                    need w (not (hasAny (getBasic w o.File).Attr AttrReadOnly)) AccessDenied
                    need w (not (streamImaged v found)) AccessDenied
                    yieldTo w o.Serial (fun x -> x.Lender.Stream = found) ToNone false
                    need w (not (clashes v o.Serial o.File found ShareDelete ShareAll)) SharingViolation
                yieldTo w o.Serial (fun x -> cachesHandle x && x.Lender.Stream = o.Stream) ToNone false
                if not (failed w) then
                    take w () (CowFs.moveStream w.Tx o.File o.StreamLeaf path.Stream NtFileNames.fold replaces)
                if replaces then noteStream w o.Parent o.Leaf path.Stream RemovedStream OnStreamName
                noteStream w o.Parent o.Leaf o.StreamLeaf RemovedStream OnStreamName
                noteStream w o.Parent o.Leaf path.Stream AddedStream OnStreamName
                touch w o.File o.Frozen
                if replaces then found else 0L)
        match result with
        | Error status -> refuse status
        | Ok replaced ->
            eachOpen v (fun other ->
                if other.Stream = o.Stream then other.StreamLeaf <- path.Stream
                elif replaced <> 0L && other.Stream = replaced then
                    // Its deletion has happened, and must not reach the new one.
                    other.StreamLinked <- false
                    other.StreamDoomed <- false)
            noReply

let private rename (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if not (hasAny t.Rights Delete) then refuse AccessDenied
    elif o.Named then renameStream v b t r
    else
        match checkTarget b o r with
        | Error status -> refuse status
        | Ok (path, related) ->
            let name = path.Parts.[path.Parts.Length - 1]
            let parent = o.Parent
            let leaf = o.Leaf
            let result =
                act v (fun () -> alive b) true (fun w ->
                    if o.Folder then need w (not (containsScopeRoot w v o.File)) AccessDenied
                    let place = destination w v b o path related
                    if o.Folder then need w (not (within w place.Above o.File)) InvalidParameter
                    let itself =
                        place.Found && place.Node = o.File && place.Above = parent && sameName place.Final leaf
                    let replaces = place.Found && not itself
                    if replaces then evict w v b o r place
                    // A directory takes along the names of all files below it.
                    yieldTo w o.Serial (fun x ->
                        cachesHandle x &&
                        (x.Lender.File = o.File ||
                         (o.Folder && x.Lender.Linked && within w x.Lender.Parent o.File))) ToNone false
                    // Onto itself, a rename changes only the spelling.
                    if not (failed w) then
                        take w () (CowFs.moveEntry w.Tx parent leaf place.Above name NtFileNames.fold itself)
                    // Like NTFS, only a rename within one directory is told as one.
                    let near = place.Above = parent
                    noteName w parent leaf (if near then RenamedOld else Removed) o.Folder
                    noteName w place.Above name (if near then RenamedNew else Added) o.Folder
                    touch w o.File o.Frozen
                    touchFolder w parent
                    if place.Above <> parent then touchFolder w place.Above
                    (place, replaces))
            match result with
            | Error status -> refuse status
            | Ok (place, replaces) ->
                if replaces then severLink v place.Node false place.Above place.Final
                eachOpen v (fun other ->
                    if onLink other o.File o.Folder parent leaf then
                        other.Parent <- place.Above
                        other.Leaf <- name)
                noReply

let private addLink (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if not (hasAny t.Rights WriteAttributes) then refuse AccessDenied
    elif o.Folder && not o.Named then refuse FileIsADirectory
    else
        match checkTarget b o r with
        | Error status -> refuse status
        | Ok (path, related) ->
            let result =
                act v (fun () -> alive b) true (fun w ->
                    let place = destination w v b o path related
                    let itself = place.Found && place.Node = o.File
                    let replaces = place.Found && not itself
                    if itself then need w r.Flag ObjectNameCollision
                    else
                        need w ((infoOf w o.File).Links < MaxLinks) TooManyLinks
                        if replaces then evict w v b o r place
                        yieldTo w o.Serial (fun x -> cachesHandle x && x.Lender.File = o.File) ToNone false
                        let name = path.Parts.[path.Parts.Length - 1]
                        if not (failed w) then
                            take w () (CowFs.linkObject w.Tx o.File place.Above name NtFileNames.fold false)
                        noteName w place.Above name Added false
                        touch w o.File o.Frozen
                        touchFolder w place.Above
                    (place, replaces))
            match result with
            | Error status -> refuse status
            | Ok (place, replaces) ->
                if replaces then severLink v place.Node false place.Above place.Final
                noReply

// ---------------------------------------------------------------------------
// Enumeration
// ---------------------------------------------------------------------------

/// Offset 0 takes a snapshot of the names. An entry which has since gone is
/// dropped from the snapshot, so its index passes to the next one, and a client
/// that deletes as it goes misses nothing. Attributes and sizes are current, and
/// Information is the EA size or, as in NT, the tag of a reparse point.
let private listFolder (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if not (isFolderOpen o) then refuse InvalidParameter
    elif not (hasAny t.Rights ReadData) then refuse AccessDenied
    // Matching a pattern is left to the caller.
    elif r.Name.Length > 0 then refuse NotSupported
    // A deleted directory is empty.
    elif not o.Linked then refuse NoMoreFiles
    else
        let result =
            act v (fun () -> alive b) false (fun w ->
                let listing = if r.Offset = 0UL || not o.Listed then entriesOf w o.File else o.Listing
                need w (r.Offset < uint64 listing.Length) NoMoreFiles
                let index = if failed w then 0 else int r.Offset
                let mutable at = index
                let mutable reply = noReply
                let mutable searching = true
                while searching && not (failed w) do
                    if at >= listing.Length then fail w NoMoreFiles
                    else
                        match lookup w o.File listing.[at].Name with
                        | Some entry ->
                            let detail = describe w entry.Info.Id entry.Info.Id
                            let link =
                                if hasAny detail.Attributes AttrReparse then getMeta w entry.Info.Id ReparseTag else [||]
                            reply <-
                                { detail with
                                    Name = entry.Name
                                    Information = (if link.Length >= 12 then uint32 (get32 link 8) else detail.Information) }
                            searching <- false
                        | None -> at <- at + 1
                let kept =
                    if failed w || at = index then listing
                    else Array.append (Array.sub listing 0 index) (Array.sub listing at (listing.Length - at))
                (kept, reply))
        match result with
        | Error status -> refuse status
        | Ok (kept, reply) ->
            o.Listing <- kept
            o.Listed <- true
            reply

// ":$DATA"
let private dataSuffix : byte[] = [| 58uy; 0uy; 36uy; 0uy; 68uy; 0uy; 65uy; 0uy; 84uy; 0uy; 65uy; 0uy |]

/// The default stream of a file comes first. A directory has none.
let private listStreams (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    answer (act v (fun () -> alive b) false (fun w ->
        let streams = streamsOf w o.File
        let mutable wanted = r.Offset
        let mutable found = not o.Folder && wanted = 0UL
        let mutable name : byte[] = [||]
        let mutable stream = o.File
        let mutable size = if found then (infoOf w o.File).Length else 0L
        if not o.Folder && not found then wanted <- wanted - 1UL
        let mutable i = 0
        while not found && i < streams.Length do
            if streams.[i].Id <> o.File then
                if wanted = 0UL then
                    found <- true
                    name <- streams.[i].Name
                    stream <- streams.[i].Id
                    size <- streams.[i].Length
                else wanted <- wanted - 1UL
            i <- i + 1
        need w found NoMoreFiles
        { noReply with
            Size = uint64 size
            Allocation = allocationOf w o.File stream size
            Name = Array.append (prefixed 58uy name) dataSuffix }))

// ---------------------------------------------------------------------------
// Byte range locks
// ---------------------------------------------------------------------------

// Bits of Request.Options for a lock
[<Literal>]
let private FailImmediately = 1u
[<Literal>]
let private Exclusive = 2u

let private wantedRange (o: Open) (r: Request) : Range =
    { LockOpen = o.Serial; LockProcess = r.Related; LockParty = o.Party; LockStream = o.Stream; LockKey = r.Access
      From = r.Offset; Span = r.Creation; Alone = hasAny r.Options Exclusive }

/// A status, or 0.
let private checkRange (t: Token) (r: Request) : uint32 =
    if isFolderOpen t.Target then InvalidParameter
    elif not (hasAny t.Rights (ReadData ||| WriteData)) then AccessDenied
    elif r.Creation > 0UL && r.Offset + (r.Creation - 1UL) < r.Offset then InvalidLockRange
    else 0u

let private lockRange (v: Volume) (t: Token) (r: Request) : Reply =
    let o = t.Target
    let status = checkRange t r
    if status <> 0u then refuse status
    elif hasAny r.Options (~~~(FailImmediately ||| Exclusive)) then refuse InvalidParameter
    else
        let want = wantedRange o r
        let mutable count = 0
        for i = 0 to v.Locks.Count - 1 do
            if v.Locks.[i].LockParty = o.Party then count <- count + 1
        for i = 0 to v.Tickets.Count - 1 do
            if v.Tickets.[i].Sort = ForLock && not v.Tickets.[i].Done && v.Tickets.[i].Waiter.Party = o.Party then
                count <- count + 1
        let immediate = hasAny r.Options FailImmediately
        if count >= MaxLocks then refuse InsufficientResources
        // Holders of an oplock do not see locks, so they must stop caching first.
        elif contest v o.Serial (fun x -> x.Lender.Stream = o.Stream) ToNone true then refuse BreakInProgress
        // Who will not wait takes nobody's turn, so only locks held are in the way.
        elif grantable v want (if immediate then 0 else v.Tickets.Count) then
            v.Locks.Add want
            noReply
        elif immediate then refuse LockNotGranted
        elif crowded v o.Party then refuse InsufficientResources
        else enqueue v o ForLock 0 want

/// Release exactly one lock. Of an exclusive and a shared one on the same range,
/// NT releases the exclusive one first.
let private unlockRange (v: Volume) (t: Token) (r: Request) : Reply =
    let status = checkRange t r
    if status <> 0u then refuse status
    else
        let want = wantedRange t.Target r
        let mutable found = -1
        for i = v.Locks.Count - 1 downto 0 do
            let held = v.Locks.[i]
            if ownedBy held want.LockOpen want.LockProcess want.LockKey &&
               held.From = want.From && held.Span = want.Span &&
               (found < 0 || held.Alone || not v.Locks.[found].Alone) then found <- i
        if found < 0 then refuse RangeNotLocked
        else
            v.Locks.RemoveAt found
            serveLocks v want.LockStream
            noReply

// ---------------------------------------------------------------------------
// Watching a directory
// ---------------------------------------------------------------------------

/// As in NT, the first request of a file object settles its filter, its depth and
/// how much is kept between requests. Later ones only ask for more.
let private watchFolder (v: Volume) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if not (isFolderOpen o) || r.Length < 0 || r.Access = 0u || hasAny r.Access (~~~KnownFilters) then
        refuse InvalidParameter
    elif not (hasAny t.Rights ReadData) then refuse AccessDenied
    elif not o.Linked || o.LinkDoomed then refuse DeletePending
    elif crowded v o.Party then refuse InsufficientResources
    else
        let known = findWatch v o
        let mutable count = 0
        for i = 0 to v.Watches.Count - 1 do
            if v.Watches.[i].Watcher.Party = o.Party then count <- count + 1
        if known < 0 && count >= MaxWatches then refuse InsufficientResources
        elif known >= 0 && hasNews v.Watches.[known] then takeNews v.Watches.[known] r.Length
        else
            if known < 0 then
                let watch : Watch =
                    { Watcher = o; Filter = r.Access; Deep = r.Flag
                      Limit = (if r.Length > MaxNotice then MaxNotice else r.Length)
                      Queue = [||]; Tail = -1; Lost = false }
                v.Watches.Add watch
            enqueue v o ForNotice r.Length noRange

// ---------------------------------------------------------------------------
// Oplocks
// ---------------------------------------------------------------------------

/// An exclusive oplock takes the only open of a stream. Level 2 takes a stream
/// which nobody may lock, map for writing or cache writes of.
let private requestOplock (v: Volume) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if isFolderOpen o || r.Access < LevelOne || r.Access > LevelFilter then refuse InvalidParameter
    elif crowded v o.Party then refuse InsufficientResources
    else
        let mutable taken = false
        for i = 0 to v.Loans.Count - 1 do
            if v.Loans.[i].Lender.Stream = o.Stream && v.Loans.[i].Level <> LevelTwo then taken <- true
        let available =
            if r.Access = LevelTwo then
                not (anyLock v (fun held -> held.LockStream = o.Stream)) &&
                not (anyPin v (fun p -> p.Body.Stream = o.Stream && p.Kind = PinWritable))
            else
                not (anyOpen v (fun x -> active x && x.Serial <> o.Serial && x.Stream = o.Stream)) &&
                not (anyPin v (fun p -> p.Body.Stream = o.Stream && p.Body.Serial <> o.Serial))
        if taken || not available then refuse OplockNotGranted
        else
            // Any level 2 one of the same open gives way to an exclusive one.
            if r.Access <> LevelTwo then
                contest v 0UL (fun x -> x.Lender.Stream = o.Stream) ToNone true |> ignore
            let reply = enqueue v o ForOplock 0 noRange
            v.Loans.Add { Lender = o; Stub = reply.Id; Level = r.Access; Breaking = 0u; Leaving = false }
            reply

// Request.Options of an acknowledgment
[<Literal>]
let private KeepLevelTwo = 0u
[<Literal>]
let private KeepNothing = 1u
[<Literal>]
let private ClosePending = 2u

/// Accept the break of the only oplock this file object can have to answer for.
/// KeepLevelTwo keeps a level 2 oplock if that was offered, and the reply is then
/// its ticket. After ClosePending, whoever caused the break goes on waiting until
/// the file object is cleaned up.
let private acknowledge (v: Volume) (t: Token) (r: Request) : Reply =
    let o = t.Target
    let mutable found = -1
    for i = 0 to v.Loans.Count - 1 do
        let x = v.Loans.[i]
        if x.Lender.Serial = o.Serial && x.Breaking <> 0u && not x.Leaving then found <- i
    if r.Options > ClosePending then refuse InvalidParameter
    elif found < 0 then refuse InvalidOplockProtocol
    else
        let x = v.Loans.[found]
        let keeps =
            r.Options = KeepLevelTwo && x.Breaking = ToLevelTwo && not (crowded v o.Party) &&
            not (anyLock v (fun held -> held.LockStream = o.Stream))
        if r.Options = ClosePending then
            x.Leaving <- true
            noReply
        elif keeps then
            let reply = enqueue v o ForOplock 0 noRange
            x.Stub <- reply.Id
            x.Level <- LevelTwo
            x.Breaking <- 0u
            reply
        else
            v.Loans.RemoveAt found
            noReply

// ---------------------------------------------------------------------------
// Polling
// ---------------------------------------------------------------------------

/// Take the completion of a ticket, which then is gone, or say that it still waits.
let private pollTicket (v: Volume) (t: Token) (r: Request) : Reply =
    let i = findTicket v t.Target r.Related
    if i < 0 then refuse NoSuchTicket
    else
        let x = v.Tickets.[i]
        if x.Done then
            v.Tickets.RemoveAt i
            x.Verdict
        else { noReply with Status = StatusPending; Id = x.Number; Pending = true }

/// Complete a waiting ticket with STATUS_CANCELLED, which is still to be polled.
/// One which has completed already keeps its own completion.
let private cancelTicket (v: Volume) (t: Token) (r: Request) : Reply =
    let o = t.Target
    let i = findTicket v o r.Related
    if i < 0 || v.Tickets.[i].Done then refuse NoSuchTicket
    else
        let x = v.Tickets.[i]
        conclude x (refuse Cancelled)
        if x.Sort = ForLock then serveLocks v o.Stream
        elif x.Sort = ForOplock then
            for n = v.Loans.Count - 1 downto 0 do
                if v.Loans.[n].Stub = x.Number then v.Loans.RemoveAt n
        noReply

// ---------------------------------------------------------------------------
// Reparse points
// ---------------------------------------------------------------------------

/// A status, or 0.
let private checkReparse (t: Token) : uint32 =
    let o = t.Target
    if o.Named then InvalidParameter
    elif not (hasAny t.Rights (WriteData ||| WriteAttributes)) then AccessDenied
    elif not o.Linked then FileDeleted
    else 0u

/// A target which leaves the scope by its form alone is refused here. The rest
/// can only be judged by redirect, each time the link is followed.
let private setReparse (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    let status = checkReparse t
    if status <> 0u then refuse status
    else
        match NtFileNames.parseReparse r.Data with
        | Error status -> refuse status
        | Ok target ->
            answer (act v (fun () -> alive b) true (fun w ->
                need w (not (isScopeRoot v o.File)) AccessDenied
                need w (o.Folder || target.Tag <> NtFileNames.MountPointTag) NotADirectory
                if o.Folder then need w ((entriesOf w o.File).Length = 0) DirectoryNotEmpty
                let old = getMeta w o.File ReparseTag
                need w (old.Length = 0 || (old.Length >= 12 && uint32 (get32 old 8) = target.Tag)) ReparseTagMismatch
                let home = if failed w then b.Root elif o.Folder then parentOf w o.File else o.Parent
                need w (within w home b.Root) AccessDenied
                climb w home target.Up b.Root |> ignore
                yieldMeta w o
                let stored = Array.zeroCreate<byte> (8 + r.Data.Length)
                put64 stored 0 (uint64 b.Root)
                Array.blit r.Data 0 stored 8 r.Data.Length
                setMeta w o.File ReparseTag stored
                markFile w o AttrReparse true
                noReply))

let private getReparse (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if o.Named || r.Length < 0 then refuse InvalidParameter
    else
        answer (act v (fun () -> alive b) false (fun w ->
            let stored = getMeta w o.File ReparseTag
            need w (stored.Length > 0) NotAReparsePoint
            need w (stored.Length >= 16) FileCorrupt
            // Room for the header at least, which tells the full size.
            need w (r.Length >= 8) BufferTooSmall
            if failed w then noReply
            else
                let whole = stored.Length - 8
                let count = if whole < r.Length then whole else r.Length
                { noReply with
                    Status = (if count < whole then BufferOverflow else 0u)
                    Information = uint32 count
                    Data = Array.sub stored 8 count }))

/// Data is the header of a buffer without any data, as in NT.
let private deleteReparse (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    let status = checkReparse t
    if status <> 0u then refuse status
    elif r.Data.Length <> 8 || r.Data.[4] <> 0uy || r.Data.[5] <> 0uy then refuse ReparseDataInvalid
    else
        answer (act v (fun () -> alive b) true (fun w ->
            let stored = getMeta w o.File ReparseTag
            need w (stored.Length > 0) NotAReparsePoint
            need w (stored.Length >= 16) FileCorrupt
            if not (failed w) then need w (get32 stored 8 = get32 r.Data 0) ReparseTagMismatch
            yieldMeta w o
            setMeta w o.File ReparseTag [||]
            markFile w o AttrReparse false
            noReply))

// ---------------------------------------------------------------------------
// Sparse files
// ---------------------------------------------------------------------------

/// Only a mark, as holes are never stored whether or not a stream has it. A sparse
/// stream has only the allocation it uses, so marking one ends any preallocation.
let private setSparse (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if isFolderOpen o then refuse InvalidParameter
    elif not (hasAny t.Rights (WriteData ||| WriteAttributes)) then refuse AccessDenied
    else
        answer (act v (fun () -> alive b) true (fun w ->
            yieldMeta w o
            if r.Flag then reserve w o.File o.Stream 0UL
            if o.Named then
                markStream w o.File o.Stream r.Flag
                touch w o.File o.Frozen
                noteOpen w o OnAttributes
            else markFile w o AttrSparse r.Flag
            noReply))

/// Whether a request names a range of a file. Offset and Creation are its start
/// and length.
let private validSpan (r: Request) : bool = r.Offset <= MaxOffset && r.Creation <= MaxOffset - r.Offset

/// Zero a range, as far as the file goes, and free the storage it had.
let private zeroData (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if isFolderOpen o then refuse InvalidParameter
    elif not (hasAny t.Rights WriteData) then refuse AccessDenied
    elif not (validSpan r) then refuse InvalidParameter
    else
        answer (act v (fun () -> alive b) true (fun w ->
            let size = streamSize w o.File o.Stream
            let start = int64 r.Offset
            let length = int64 r.Creation
            if length > 0L && start < size then
                need w (not (streamPinned v o.Stream)) UserMappedFile
                yieldWrite w o
                checkLocks w o r start length true
                if not (failed w) then
                    take w () (CowFs.zeroRange w.Tx o.Stream start length)
                    invalidateCachedRange v o.Stream start (start + length)
                touchData w o false
            { noReply with Size = uint64 size }))

/// The allocated ranges, clipped to the request and to the end of the stream. As
/// in NT, a stream not marked as sparse is allocated throughout, whatever is
/// stored of it. Only a reply with something to tell needs any room.
let private listRanges (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if isFolderOpen o then refuse InvalidParameter
    elif not (hasAny t.Rights ReadData) then refuse AccessDenied
    elif not (validSpan r) || r.Length < 0 then refuse InvalidParameter
    else
        let limit = if r.Length / 16 > MaxRanges then MaxRanges else r.Length / 16
        answer (act v (fun () -> alive b) false (fun w ->
            let size = streamSize w o.File o.Stream
            let from = int64 r.Offset
            let left = if from < size then size - from else 0L
            let span = if left < int64 r.Creation then left else int64 r.Creation
            let sparse = isSparse w o.File o.Stream
            let nothing : (int64 * int64)[] = [||]
            let (ranges, more) =
                if failed w || span = 0L then (nothing, false)
                elif sparse then take w (nothing, false) (CowFs.allocatedRanges w.Tx o.Stream from span limit)
                elif limit = 0 then (nothing, true)
                else ([| (from, span) |], false)
            need w (limit > 0 || not more) BufferTooSmall
            let data = Array.zeroCreate<byte> (16 * ranges.Length)
            for i = 0 to ranges.Length - 1 do
                let (start, length) = ranges.[i]
                put64 data (16 * i) (uint64 start)
                put64 data (16 * i + 8) (uint64 length)
            { noReply with
                Status = (if more then BufferOverflow else 0u)
                Information = uint32 data.Length
                Data = data }))

// ---------------------------------------------------------------------------
// Sections
// ---------------------------------------------------------------------------

/// The pin of one kind on a handle, or -1.
let private findPin (v: Volume) (t: Token) (kind: uint32) : int =
    let mutable i = 0
    while i < v.Pins.Count && not (v.Pins.[i].Grip = t.Value && v.Pins.[i].Kind = kind) do i <- i + 1
    if i < v.Pins.Count then i else -1

/// The rights a handle must have to pin a section of one kind, and to page it.
/// Paging an image hands out file data, so Execute alone is not enough. No image
/// is writable: pinSection refuses every kind above PinImage.
let private pinRights (kind: uint32) : uint32 =
    if kind = PinImage then ReadData ||| Execute elif kind = PinWritable then ReadData ||| WriteData else ReadData

/// Back a section with an open file. Offset is the size of the section, or 0 for
/// that of the file. A larger writable one extends the file. While an image is
/// pinned nothing may write to it, so there must be no writable section either.
let private pinSection (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    let writable = r.Access = PinWritable
    let image = r.Access = PinImage
    if r.Access > PinImage || r.Offset > MaxOffset then refuse InvalidParameter
    elif isFolderOpen o then refuse InvalidFileForSection
    elif not (hasAll t.Rights (pinRights r.Access)) then refuse AccessDenied
    else
        let result =
            act v (fun () -> alive b) writable (fun w ->
                let size = streamSize w o.File o.Stream
                let wanted = if r.Offset = 0UL then size else int64 r.Offset
                need w (wanted > 0L) MappedFileSizeZero
                need w (writable || wanted <= size) SectionTooBig
                if image then
                    need w (not o.LinkDoomed && not o.StreamDoomed) DeletePending
                    need w (not (anyPin v (fun p -> p.Body.Stream = o.Stream && p.Kind = PinWritable))) SharingViolation
                if writable then
                    need w (not (streamImaged v o.Stream)) SharingViolation
                    yieldWrite w o
                else yieldTo w o.Serial (fun x -> x.Lender.Stream = o.Stream && x.Level <> LevelFilter) ToLevelTwo false
                if wanted > size then
                    resizeStream w o.Stream wanted
                    touchData w o true
                { noReply with Size = uint64 wanted })
        match result with
        | Error status -> refuse status
        | Ok reply ->
            let i = findPin v t r.Access
            if i < 0 then v.Pins.Add { Grip = t.Value; Body = o; Kind = r.Access; Times = 1 }
            else v.Pins.[i].Times <- v.Pins.[i].Times + 1
            reply

let private unpinSection (v: Volume) (t: Token) (r: Request) : Reply =
    let i = findPin v t r.Access
    if i < 0 then refuse NotMappedView
    else
        let p = v.Pins.[i]
        p.Times <- p.Times - 1
        if p.Times = 0 then v.Pins.RemoveAt i
        noReply

/// Paging takes the rights of the handle and a pin made through it, and works until
/// its close. Like NT it heeds no byte range lock, and making the pin has already
/// broken any oplock in its way.
let private pageIn (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    if not (hasAll t.Rights (pinRights r.Access)) then refuse AccessDenied
    elif findPin v t r.Access < 0 then refuse NotMappedView
    else fetch v b t.Target r (fun _ -> ())

/// Paging never extends a file: what lies beyond its end is dropped.
let private pageOut (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let o = t.Target
    if r.Access <> PinWritable || not (hasAll t.Rights (pinRights PinWritable)) then refuse AccessDenied
    elif findPin v t PinWritable < 0 then refuse NotMappedView
    elif r.Offset > MaxOffset then refuse InvalidParameter
    else
        answer (act v (fun () -> alive b) true (fun w ->
            let size = streamSize w o.File o.Stream
            let offset = int64 r.Offset
            let left = if offset < size then size - offset else 0L
            let count = if left < int64 r.Data.Length then int left else r.Data.Length
            if count > 0 && not (failed w) then
                let payload = if count = r.Data.Length then r.Data else Array.sub r.Data 0 count
                if count = r.Data.Length then v.Stats.IntermediateCopiesAvoided <- v.Stats.IntermediateCopiesAvoided + 1L
                take w () (CowFs.writeStream w.Tx o.Stream offset payload)
                invalidateCachedRange v o.Stream offset (offset + int64 count)
                touchData w o false
            { noReply with Information = uint32 count; Size = uint64 size }))

// ---------------------------------------------------------------------------
// Volume
// ---------------------------------------------------------------------------

/// Total usable and free bytes, of the whole volume even for a narrower scope.
let private volumeSpace (v: Volume) (b: Binding) : Reply =
    match CowFs.space v.Cow with
    | Error e -> refuse (scopeStatus e)
    // No transaction asks after the client here.
    | Ok _ when not (alive b) -> refuse VolumeDismounted
    | Ok (total, free) ->
        { noReply with Size = uint64 total * ClusterBytes; Allocation = uint64 free * ClusterBytes }

// ---------------------------------------------------------------------------
// Handles
// ---------------------------------------------------------------------------

/// End the use of a file object by its last handle, and carry out any deletion
/// which waited for that. If others still use the link or stream, the deletion
/// passes to them. Returns a status; on failure nothing has changed.
let private finishOpen (v: Volume) (o: Open) : uint32 =
    let dropsLink = o.Linked && (o.LinkDoomed || (o.OnClose && not o.Named))
    let dropsStream = o.Named && o.StreamLinked && (o.StreamDoomed || o.OnClose)
    if not dropsLink && not dropsStream then 0u
    else
        let parent = o.Parent
        let leaf = o.Leaf
        let linkShared =
            anyOpen v (fun x -> active x && x.Serial <> o.Serial && onLink x o.File o.Folder parent leaf)
        let streamShared = anyOpen v (fun x -> active x && x.Serial <> o.Serial && x.Stream = o.Stream)
        let result =
            act v always true (fun w ->
                if dropsStream && not streamShared then
                    unlinkStream w o.File o.StreamLeaf
                    if o.Linked then noteStream w parent leaf o.StreamLeaf RemovedStream OnStreamName
                    touch w o.File 0u
                // Like NT, a delete on close of a directory in use does nothing.
                let allowed =
                    dropsLink &&
                    (not o.Folder || (not (isScopeRoot v o.File) && (entriesOf w o.File).Length = 0))
                if allowed && not linkShared then
                    let links = (infoOf w o.File).Links
                    unlinkEntry w parent leaf
                    noteName w parent leaf Removed o.Folder
                    touchFolder w parent
                    if links > 1 && not o.Folder then touch w o.File 0u
                allowed)
        match result with
        | Error status -> status
        | Ok allowed ->
            if dropsStream then
                eachOpen v (fun x ->
                    if x.Stream = o.Stream then
                        x.StreamDoomed <- streamShared
                        x.StreamLinked <- streamShared)
            if allowed then
                if linkShared then
                    eachOpen v (fun x -> if onLink x o.File o.Folder parent leaf then x.LinkDoomed <- true)
                    if o.Folder then dismissWatchers v o.File
                else severLink v o.File o.Folder parent leaf
            0u

/// NT cleanup: the handle is gone, along with its share access, locks, oplocks
/// and deletions, but the file object still retains its data and sections.
let private cleanToken (v: Volume) (t: Token) : uint32 =
    if t.Cleaned then 0u
    else
        let status = if t.Target.Users > 1 then 0u else finishOpen v t.Target
        if status = 0u then
            t.Cleaned <- true
            t.Target.Users <- t.Target.Users - 1
            if t.Target.Users = 0 then letGo v t.Target
        status

let private dropPins (v: Volume) (t: Token) : unit =
    for i = v.Pins.Count - 1 downto 0 do
        if v.Pins.[i].Grip = t.Value then v.Pins.RemoveAt i

/// Close the handle at an index, cleaning it up first if necessary. If that fails
/// the handle stays, and closing it again tries again.
let private closeToken (v: Volume) (b: Binding) (index: int) : uint32 =
    let t = b.Tokens.[index]
    let o = t.Target
    let status = cleanToken v t
    if status = 0u then
        b.Tokens.RemoveAt index
        dropPins v t
        o.Refs <- o.Refs - 1
        if o.Refs = 0 then
            // Nobody is left to poll for them.
            for n = v.Tickets.Count - 1 downto 0 do
                if v.Tickets.[n].Waiter.Serial = o.Serial then v.Tickets.RemoveAt n
            let mutable i = 0
            while v.Opens.[i].Serial <> o.Serial do i <- i + 1
            v.Opens.RemoveAt i
            // The references are gone even if this fails. CowFs then frees the
            // data when the volume is next opened, so the close has succeeded.
            if o.Named then CowFs.release v.Cow o.Stream |> ignore
            CowFs.release v.Cow o.File |> ignore
    status

/// Another handle to the same file object, with the same or fewer rights.
let private duplicate (v: Volume) (b: Binding) (t: Token) (r: Request) : Reply =
    let rights = if r.Access = 0u then t.Rights else expandAccess r.Access
    if hasAny rights (~~~t.Rights) then refuse AccessDenied
    elif b.Tokens.Count >= MaxHandles then refuse TooManyOpenedFiles
    // Handles are published without a transaction, so ask here.
    elif not (alive b) then refuse VolumeDismounted
    else
        t.Target.Users <- t.Target.Users + 1
        t.Target.Refs <- t.Target.Refs + 1
        { noReply with Handle = addToken v b t.Target rights }

// ---------------------------------------------------------------------------
// Clients
// ---------------------------------------------------------------------------

/// Close every handle of each revoked client. One which cannot be closed, because
/// the volume failed, stays in the table but out of reach, to be tried again. By
/// then it holds no locks, oplocks or sections against anyone.
let private settle (v: Volume) : unit =
    let mutable again = true
    while again do
        v.Dirty <- false
        for i = v.Bindings.Count - 1 downto 0 do
            let b = v.Bindings.[i]
            if b.Revoked then
                for n = 0 to b.Tokens.Count - 1 do
                    letGo v b.Tokens.[n].Target
                    dropPins v b.Tokens.[n]
                for n = b.Tokens.Count - 1 downto 0 do closeToken v b n |> ignore
                if b.Tokens.Count = 0 then v.Bindings.RemoveAt i
        // A callback can revoke another client meanwhile.
        again <- v.Dirty

/// Let go of what dead clients still hold before it can refuse a live one, and
/// say whether there were any.
let private reap (v: Volume) : bool =
    let mutable dead = false
    for i = 0 to v.Bindings.Count - 1 do
        if not (alive v.Bindings.[i]) then dead <- true
    // A later callback can explicitly revoke a client already found alive.
    let retired = dead || v.Dirty
    if retired then settle v
    retired

/// Whether a replaced or deleted entry could still be deleted or renamed through
/// an active open. That goes by name, so it would hit whatever took the name since.
let private mayUnlink (v: Volume) (file: int64) (stream: int64) : bool =
    anyOpen v (fun o ->
        let armed = o.OnClose || hasAny o.Uses ShareDelete
        active o && o.File = file &&
        (if stream = file then o.Linked && (o.LinkDoomed || (armed && not o.Named))
         else o.Stream = stream && o.StreamLinked && (o.StreamDoomed || armed)))

/// Whether a scoped CowFs provider may do something now. It counts as an open of
/// its own which shares everything and lasts for this one operation, so it owns no
/// lock. CowFs asks inside its transaction: only look at the tables here, and
/// neither call CowFs nor ask after or clean up any client.
let private permits (v: Volume) (file: int64) (stream: int64) (access: CowFs.Access) : bool =
    let shared (rights: uint32) = not (clashes v 0UL file stream (usesOf rights) ShareAll)
    // As in checkLocks, but without an owner to exempt.
    let unlocked (offset: int64) (count: int64) (write: bool) =
        count = 0L ||
        not (anyLock v (fun held ->
            held.LockStream = stream && (write || held.Alone) &&
            overlaps held.From held.Span (uint64 offset) (uint64 count)))
    // An oplock in the way refuses the access, even while it breaks: a break has
    // side effects, and nothing here could wait for its acknowledgment.
    let unlent (hits: Loan -> bool) =
        let mutable i = 0
        while i < v.Loans.Count && not (hits v.Loans.[i]) do i <- i + 1
        i = v.Loans.Count
    not v.Busy &&
    (match access with
     | CowFs.ReadData (offset, count) ->
        not (streamDoomed v stream) && shared ReadData && unlocked offset count false &&
        // As for an open to read, level 2 and filter oplocks may stay.
        unlent (fun x -> x.Lender.Stream = stream && (x.Level = LevelOne || x.Level = LevelBatch))
     | CowFs.WriteData (offset, count) ->
        let ok =
            not (streamDoomed v stream) && not (streamImaged v stream) &&
            shared WriteData && unlocked offset count true &&
            unlent (fun x -> x.Lender.Stream = stream)
        if ok && count > 0L then invalidateCachedRange v stream offset (offset + count)
        ok
     | CowFs.ReplaceEntry ->
        // The root of a grant must stay where it is, as for NT clients.
        not (stream = file && isScopeRoot v file) &&
        not (if stream = file then fileImaged v file else streamImaged v stream) &&
        shared Delete && not (mayUnlink v file stream) &&
        // As in evict, a whole file takes all of its streams along.
        unlent (fun x ->
            x.Level <> LevelTwo &&
            (if stream = file then x.Lender.File = file else x.Lender.Stream = stream))
     // Here file is the directory. Its being open does not matter.
     | CowFs.CreateEntry -> not (folderDoomed v file))

/// The volume must have no other NT owner. Scoped CowFs providers may share it if
/// their calls are serialized with those made here; from now on each of their
/// operations must respect the open table. now returns NT time.
let mount (cow: CowFs.Volume) (now: unit -> uint64) : Result<Volume, uint32> =
    let v : Volume =
        { Cow = cow; Clock = now; Bindings = ResizeArray<Binding>(); Opens = ResizeArray<Open>()
          Tickets = ResizeArray<Ticket>(); Locks = ResizeArray<Range>(); Watches = ResizeArray<Watch>()
          Loans = ResizeArray<Loan>(); Pins = ResizeArray<Pin>()
          PageCache = ResizeArray<CachedPage>(); PageIndexMap = Array.create PageHashSlots -1
          CacheClock = 0UL; NextPageId = 0UL
          Stats = newStats ()
          LastSerial = 0UL; Busy = false; Dirty = false }
    match act v always false (fun w -> infoOf w CowFs.rootId) with
    | Error status -> Error status
    | Ok info when not info.Directory -> Error FileCorrupt
    | Ok _ ->
        CowFs.setAccessPolicy cow (permits v)
        Ok v

let private admit (v: Volume) (b: Binding) (path: NtFileNames.Path) : Result<Client, uint32> =
    reap v |> ignore
    let result =
        act v (fun () -> alive b) false (fun w ->
            // Another client may have made the links on the way, so follow none.
            let place = locate w CowFs.rootId (anchorOf w CowFs.rootId None) path.Parts FollowNone
            need w place.Found ObjectNameNotFound
            need w place.IsFolder NotADirectory
            need w (not (folderDoomed v place.Node)) DeletePending
            // The root of an existing scope is sealed already.
            if not (failed w) && not (isScopeRoot v place.Node) then requireSealed w place.Node
            place.Node)
    match result with
    | Error status -> Error status
    | Ok root ->
        let bound : Binding = { b with Root = root }
        v.Bindings.Add bound
        Ok { Owner = v; Bound = bound }

let private enroll (volume: Volume) (holder: uint64) (generation: uint64) (live: unit -> bool)
                   (root: byte[]) (access: uint32) (traversable: bool) : Result<Client, uint32> =
    if volume.Busy then Error Retry
    elif holder = 0UL || generation = 0UL || access = 0u || hasAny access (~~~AllRights) then
        Error InvalidParameter
    else
        match NtFileNames.parse root with
        | Error status -> Error status
        | Ok path when path.ExplicitStream -> Error ObjectNameInvalid
        | Ok path ->
            volume.Busy <- true
            let b : Binding =
                { Holder = holder; Generation = generation; Stamp = nextSerial volume; Live = live
                  Root = 0L; Ceiling = access
                  Traverse = traversable && hasAny access ReadData
                  Tokens = ResizeArray<Token>(); Revoked = false }
            let result = admit volume b path
            settle volume
            volume.Busy <- false
            result

/// Give a holder the subtree at root, with at most the given rights. holder and
/// generation come from the caller's trusted identity. Every grant is a separate
/// client: a holder's earlier handles mean nothing to its next one.
let grant (volume: Volume) (holder: uint64) (generation: uint64) (live: unit -> bool)
          (root: byte[]) (access: uint32) : Result<Client, uint32> =
    enroll volume holder generation live root access false

/// The same, but if access lets the holder list directories, it may also open them
/// for FILE_TRAVERSE, even where access withholds that. Files and streams, for
/// which the same bit means execute, stay strictly within access.
let grantTraversable (volume: Volume) (holder: uint64) (generation: uint64) (live: unit -> bool)
                     (root: byte[]) (access: uint32) : Result<Client, uint32> =
    enroll volume holder generation live root access true

/// Close all of a client's handles, for good. Harmless when repeated. If called
/// from a callback of this volume, the handles close when that request ends.
let revoke (client: Client) : unit =
    let v = client.Owner
    client.Bound.Revoked <- true
    v.Dirty <- true
    if not v.Busy then
        v.Busy <- true
        settle v
        v.Busy <- false

/// Clean up after dead clients, and say whether the volume may now be snapshotted
/// or closed: no grant or handle is left, and the store still answers. Live clients
/// are left alone. False from a callback of this volume, and if a cleanup failed,
/// which the next call tries again.
let quiescent (volume: Volume) : bool =
    if volume.Busy then false
    else
        volume.Busy <- true
        reap volume |> ignore
        let idle =
            volume.Bindings.Count = 0 && volume.Opens.Count = 0 &&
            (match CowFs.flush volume.Cow with
             | Ok () -> true
             | Error _ -> false)
        volume.Busy <- false
        idle

let private serve (v: Volume) (b: Binding) (r: Request) : Reply =
    // The sweep before a request or retry can retire the requester itself.
    // Even an open which cannot commit could otherwise break an oplock.
    if b.Revoked then refuse VolumeDismounted
    elif r.Op < 1 || (r.Op > 32 && r.Op < 40) || r.Op > 43 then refuse InvalidParameter
    elif r.Op = 1 then openFile v b r
    // The only other request without a handle.
    elif r.Op = 18 then volumeSpace v b
    else
        let index = findToken b r.Handle
        if index < 0 then refuse InvalidHandle
        elif r.Op = 13 then refuse (closeToken v b index)
        // Completions and sections outlast cleanup.
        elif r.Op = 24 then pollTicket v b.Tokens.[index] r
        elif r.Op = 25 then cancelTicket v b.Tokens.[index] r
        elif r.Op = 41 then unpinSection v b.Tokens.[index] r
        elif r.Op = 42 then pageIn v b b.Tokens.[index] r
        elif r.Op = 43 then pageOut v b b.Tokens.[index] r
        elif b.Tokens.[index].Cleaned then refuse FileClosed
        else
            let t = b.Tokens.[index]
            match r.Op with
            | 2 -> query v b t
            | 3 -> readData v b t r
            | 4 -> writeData v b t r
            | 5 -> flush v t
            | 6 -> setEnd v b t r
            | 7 -> setBasicInfo v b t r
            | 8 -> setDisposition v b t r
            | 9 -> rename v b t r
            | 10 -> addLink v b t r
            | 11 -> listFolder v b t r
            | 12 -> refuse (cleanToken v t)
            | 14 -> duplicate v b t r
            | 15 -> queryEa v b t r
            | 16 -> setEa v b t r
            | 17 -> listStreams v b t r
            | 19 -> lockRange v t r
            | 20 -> unlockRange v t r
            | 21 -> watchFolder v t r
            | 22 -> requestOplock v t r
            | 23 -> acknowledge v t r
            | 26 -> setReparse v b t r
            | 27 -> getReparse v b t r
            | 28 -> deleteReparse v b t r
            | 29 -> setSparse v b t r
            | 30 -> zeroData v b t r
            | 31 -> listRanges v b t r
            | 32 -> setAllocation v b t r
            | _ -> pinSection v b t r

let private run (v: Volume) (b: Binding) (r: Request) : Reply =
    // These can be refused, or left waiting, for what another client holds.
    let early =
        r.Op = 1 || (r.Op >= 8 && r.Op <= 10) || r.Op = 19 || r.Op = 22 || r.Op = 24 || r.Op = 40
    if early then reap v |> ignore
    let reply = serve v b r
    // So can others, but rarely, and then they have changed nothing: try again.
    let blocked =
        reply.Status = BreakInProgress || reply.Status = FileLockConflict || reply.Status = UserMappedFile
    if blocked && not early && reap v then serve v b r else reply

/// Serve one request. A callback must not call back into its own volume: that
/// request is refused with STATUS_RETRY.
let dispatch (client: Client) (r: Request) : Reply =
    let v = client.Owner
    let b = client.Bound
    if v.Busy then refuse Retry
    else
        v.Busy <- true
        let reply = if alive b then run v b r else refuse VolumeDismounted
        settle v
        v.Busy <- false
        // Revoked during the request: its handles, even a new one, are closed.
        if b.Revoked then refuse VolumeDismounted else reply

// ---------------------------------------------------------------------------
// Zero-copy shared-buffer slice I/O & RO/COW NtMapViewOfSection fast-path
// ---------------------------------------------------------------------------

/// Populate or hit one 4 KiB cached page for `(streamId, pageIdx)` inside an active CowFs tx.
let private getOrLoadPage (w: Work) (streamId: int64) (streamSize: int64) (pageIdx: int64) : CachedPage option =
    let v = w.Vol
    let idx = findCachedPageIndex v streamId pageIdx
    if idx >= 0 then
        let p = v.PageCache.[idx]
        v.CacheClock <- v.CacheClock + 1UL
        p.LastUse <- v.CacheClock
        let pageStart = pageIdx * int64 PageCacheBytes
        let avail = if pageStart < streamSize then int (min (int64 PageCacheBytes) (streamSize - pageStart)) else 0
        p.ValidBytes <- avail
        v.Stats.CacheHits <- v.Stats.CacheHits + 1L
        Some p
    else
        let pageStart = pageIdx * int64 PageCacheBytes
        if pageStart >= streamSize then None
        else
            let want = int (min (int64 PageCacheBytes) (streamSize - pageStart))
            let raw = take w [||] (CowFs.readStream w.Tx streamId pageStart want)
            if failed w then None
            else
                let buf =
                    if raw.Length = PageCacheBytes then raw
                    else
                        let full = Array.zeroCreate<byte> PageCacheBytes
                        if raw.Length > 0 then Array.blit raw 0 full 0 raw.Length
                        full
                evictOneUnpinned v
                v.CacheClock <- v.CacheClock + 1UL
                v.NextPageId <- v.NextPageId + 1UL
                let page : CachedPage =
                    { PageId = v.NextPageId
                      StreamId = streamId
                      PageIndex = pageIdx
                      Data = buf
                      ValidBytes = raw.Length
                      PinCount = 0
                      Generation = 1UL
                      LastUse = v.CacheClock }
                v.PageCache.Add page
                insertPageInMap v (v.PageCache.Count - 1)
                v.Stats.CacheMisses <- v.Stats.CacheMisses + 1L
                Some page

/// Prefetch a contiguous run of missing pages `[firstPage .. lastPage]` in ONE CowFs.readStream
/// call instead of one B-tree walk per 4 KiB page.
let private prefetchMissingRun (w: Work) (streamId: int64) (streamSize: int64) (firstPage: int64) (pageCount: int) : unit =
    let v = w.Vol
    let mutable p = 0
    while p < pageCount && not (failed w) do
        let pageIdx = firstPage + int64 p
        if findCachedPageIndex v streamId pageIdx >= 0 then
            p <- p + 1
        else
            let runStart = p
            let mutable runLen = 1
            while runStart + runLen < pageCount && runLen < 64 &&
                  findCachedPageIndex v streamId (firstPage + int64 (runStart + runLen)) < 0 do
                runLen <- runLen + 1
            let byteOff = (firstPage + int64 runStart) * int64 PageCacheBytes
            if byteOff < streamSize then
                let want = int (min (int64 (runLen * PageCacheBytes)) (streamSize - byteOff))
                let raw = take w [||] (CowFs.readStream w.Tx streamId byteOff want)
                if not (failed w) then
                    for k = 0 to runLen - 1 do
                        let curIdx = firstPage + int64 (runStart + k)
                        let srcOff = k * PageCacheBytes
                        if srcOff < raw.Length then
                            let takeN = min PageCacheBytes (raw.Length - srcOff)
                            let buf = Array.zeroCreate<byte> PageCacheBytes
                            Array.blit raw srcOff buf 0 takeN
                            evictOneUnpinned v
                            v.CacheClock <- v.CacheClock + 1UL
                            v.NextPageId <- v.NextPageId + 1UL
                            let pg : CachedPage =
                                { PageId = v.NextPageId
                                  StreamId = streamId
                                  PageIndex = curIdx
                                  Data = buf
                                  ValidBytes = takeN
                                  PinCount = 0
                                  Generation = 1UL
                                  LastUse = v.CacheClock }
                            v.PageCache.Add pg
                            insertPageInMap v (v.PageCache.Count - 1)
                            v.Stats.CacheMisses <- v.Stats.CacheMisses + 1L
            p <- runStart + runLen

/// Snapshot zero-copy page cache, bulk I/O, and section sharing telemetry.
let zeroCopyStats (volume: Volume) : ZeroCopyStats =
    { CacheHits = volume.Stats.CacheHits
      CacheMisses = volume.Stats.CacheMisses
      ZeroCopyReads = volume.Stats.ZeroCopyReads
      ZeroCopyBytesRead = volume.Stats.ZeroCopyBytesRead
      ZeroCopyWrites = volume.Stats.ZeroCopyWrites
      ZeroCopyBytesWritten = volume.Stats.ZeroCopyBytesWritten
      SectionMapsFastPath = volume.Stats.SectionMapsFastPath
      SectionSharedPagesMapped = volume.Stats.SectionSharedPagesMapped
      SectionCowFaults = volume.Stats.SectionCowFaults
      IntermediateCopiesAvoided = volume.Stats.IntermediateCopiesAvoided }

let private emptyZeroCopyRead (status: uint32) (size: uint64) : ZeroCopyReadResult =
    { Status = status; Information = 0u; Size = size; Slices = [||] }

/// True zero-copy NtReadFile returning direct PageSlice views into the volume's
/// cached 4 KiB pages — 0 intermediate byte[] allocations, 0 data copies.
let readZeroCopySlices (client: Client) (handle: uint64) (offset: uint64) (length: int)
                       (lockKey: uint32) (lockProc: uint64) : ZeroCopyReadResult =
    let v = client.Owner
    let b = client.Bound
    if v.Busy then emptyZeroCopyRead Retry 0UL
    elif length < 0 || offset > MaxOffset then emptyZeroCopyRead InvalidParameter 0UL
    else
        v.Busy <- true
        let result =
            if not (alive b) then emptyZeroCopyRead VolumeDismounted 0UL
            else
                let index = findToken b handle
                if index < 0 then emptyZeroCopyRead InvalidHandle 0UL
                elif b.Tokens.[index].Cleaned then emptyZeroCopyRead FileClosed 0UL
                else
                    let t = b.Tokens.[index]
                    let o = t.Target
                    if isFolderOpen o then emptyZeroCopyRead InvalidDeviceRequest 0UL
                    elif not (hasAny t.Rights ReadData) then emptyZeroCopyRead AccessDenied 0UL
                    else
                        let lockReq = { request 3 with Handle = handle; Offset = offset; Length = length; Access = lockKey; Related = lockProc }
                        let res =
                            act v (fun () -> alive b) false (fun w ->
                                yieldTo w o.Serial (fun x -> x.Lender.Stream = o.Stream && x.Level <> LevelFilter) ToLevelTwo false
                                checkLocks w o lockReq (int64 offset) (int64 length) false
                                let size = streamSize w o.File o.Stream
                                let off = int64 offset
                                let ended = length > 0 && off >= size
                                if failed w || length = 0 || ended then
                                    { Status = (if ended then EndOfFile else 0u); Information = 0u; Size = uint64 size; Slices = [||] }
                                else
                                    let left = size - off
                                    let total = if left < int64 length then int left else length
                                    let firstP = off / int64 PageCacheBytes
                                    let lastP = (off + int64 (total - 1)) / int64 PageCacheBytes
                                    prefetchMissingRun w o.Stream size firstP (int (lastP - firstP + 1L))
                                    let slices = ResizeArray<PageSlice>()
                                    let mutable pos = 0
                                    while pos < total && not (failed w) do
                                        let cur = off + int64 pos
                                        let pageIdx = cur / int64 PageCacheBytes
                                        let inPage = int (cur % int64 PageCacheBytes)
                                        let takeN = min (PageCacheBytes - inPage) (total - pos)
                                        match getOrLoadPage w o.Stream size pageIdx with
                                        | None -> fail w UnexpectedIoError
                                        | Some page ->
                                            slices.Add { PageId = page.PageId; Data = page.Data; Offset = inPage; Length = takeN }
                                            pos <- pos + takeN
                                    if failed w then emptyZeroCopyRead w.Trap.Code (uint64 size)
                                    else
                                        v.Stats.ZeroCopyReads <- v.Stats.ZeroCopyReads + 1L
                                        v.Stats.ZeroCopyBytesRead <- v.Stats.ZeroCopyBytesRead + int64 total
                                        v.Stats.IntermediateCopiesAvoided <- v.Stats.IntermediateCopiesAvoided + 1L
                                        { Status = 0u; Information = uint32 total; Size = uint64 size; Slices = slices.ToArray () })
                        match res with
                        | Ok r -> r
                        | Error st -> emptyZeroCopyRead st 0UL
        settle v
        v.Busy <- false
        if b.Revoked then emptyZeroCopyRead VolumeDismounted 0UL else result

/// Direct shared-window read (Op 3 Read or Op 42 PageIn) writing cached pages straight
/// into the caller's shared window `dst.[dstOff .. dstOff + dstCap)` with 0 intermediate
/// Reply.Data byte[] allocation. Reply.Data is empty; Reply.Information holds bytes written.
let dispatchReadInto (client: Client) (r: Request) (dst: byte[]) (dstOff: int) (dstCap: int) : Reply =
    let v = client.Owner
    let b = client.Bound
    if v.Busy then refuse Retry
    elif (r.Op <> 3 && r.Op <> 42) || r.Length < 0 || r.Offset > MaxOffset ||
         dstOff < 0 || dstCap < 0 || dstOff > dst.Length - dstCap then refuse InvalidParameter
    else
        v.Busy <- true
        let reply =
            if not (alive b) then refuse VolumeDismounted
            else
                let index = findToken b r.Handle
                if index < 0 then refuse InvalidHandle
                else
                    let t = b.Tokens.[index]
                    let o = t.Target
                    let allowed =
                        if r.Op = 3 then
                            if t.Cleaned then FileClosed
                            elif isFolderOpen o then InvalidDeviceRequest
                            elif not (hasAny t.Rights ReadData) then AccessDenied
                            else 0u
                        else
                            if not (hasAll t.Rights (pinRights r.Access)) then AccessDenied
                            elif findPin v t r.Access < 0 then NotMappedView
                            else 0u
                    if allowed <> 0u then refuse allowed
                    else
                        let want = if r.Length < dstCap then r.Length else dstCap
                        answer (act v (fun () -> alive b) false (fun w ->
                            if r.Op = 3 then
                                yieldTo w o.Serial (fun x -> x.Lender.Stream = o.Stream && x.Level <> LevelFilter) ToLevelTwo false
                                checkLocks w o r (int64 r.Offset) (int64 want) false
                            let size = streamSize w o.File o.Stream
                            let off = int64 r.Offset
                            let ended = want > 0 && off >= size
                            if failed w || want = 0 || ended then
                                { noReply with Status = (if ended then EndOfFile else 0u); Information = 0u; Size = uint64 size }
                            else
                                let left = size - off
                                let total = if left < int64 want then int left else want
                                let firstP = off / int64 PageCacheBytes
                                let lastP = (off + int64 (total - 1)) / int64 PageCacheBytes
                                prefetchMissingRun w o.Stream size firstP (int (lastP - firstP + 1L))
                                let mutable pos = 0
                                while pos < total && not (failed w) do
                                    let cur = off + int64 pos
                                    let pageIdx = cur / int64 PageCacheBytes
                                    let inPage = int (cur % int64 PageCacheBytes)
                                    let takeN = min (PageCacheBytes - inPage) (total - pos)
                                    match getOrLoadPage w o.Stream size pageIdx with
                                    | None -> fail w UnexpectedIoError
                                    | Some page ->
                                        Array.blit page.Data inPage dst (dstOff + pos) takeN
                                        pos <- pos + takeN
                                if not (failed w) then
                                    v.Stats.ZeroCopyReads <- v.Stats.ZeroCopyReads + 1L
                                    v.Stats.ZeroCopyBytesRead <- v.Stats.ZeroCopyBytesRead + int64 total
                                    v.Stats.IntermediateCopiesAvoided <- v.Stats.IntermediateCopiesAvoided + 1L
                                { noReply with Information = uint32 total; Size = uint64 size }))
        settle v
        v.Busy <- false
        if b.Revoked then refuse VolumeDismounted else reply

// Extent chunk size matching CowFs.extentSize (4056 B) for streaming sub-slices
// from a shared window without allocating a multi-MiB intermediate byte[].
[<Literal>]
let private WriteStreamChunk = 4056

let private writeSliceToCow (w: Work) (streamId: int64) (offset: int64) (src: byte[]) (srcOff: int) (count: int) : unit =
    if count > 0 && not (failed w) then
        if srcOff = 0 && count = src.Length then
            // Exact whole-buffer match: pass directly with 0 intermediate copies.
            take w () (CowFs.writeStream w.Tx streamId offset src)
            w.Vol.Stats.IntermediateCopiesAvoided <- w.Vol.Stats.IntermediateCopiesAvoided + 1L
        else
            let mutable pos = 0
            let mutable scratch : byte[] = [||]
            while pos < count && not (failed w) do
                let n = min WriteStreamChunk (count - pos)
                let chunk =
                    if n = WriteStreamChunk then
                        if scratch.Length <> WriteStreamChunk then scratch <- Array.zeroCreate<byte> WriteStreamChunk
                        Array.blit src (srcOff + pos) scratch 0 n
                        scratch
                    else
                        let tail = Array.zeroCreate<byte> n
                        Array.blit src (srcOff + pos) tail 0 n
                        tail
                take w () (CowFs.writeStream w.Tx streamId (offset + int64 pos) chunk)
                pos <- pos + n
            if not (failed w) then
                w.Vol.Stats.IntermediateCopiesAvoided <- w.Vol.Stats.IntermediateCopiesAvoided + 1L

/// Direct shared-window write (Op 4 Write or Op 43 PageOut) streaming straight from
/// the caller's shared window `src.[srcOff .. srcOff + srcLen)` into CowFs with 0
/// multi-MiB intermediate byte[] allocation.
let dispatchWriteFrom (client: Client) (r: Request) (src: byte[]) (srcOff: int) (srcLen: int) : Reply =
    let v = client.Owner
    let b = client.Bound
    if v.Busy then refuse Retry
    elif (r.Op <> 4 && r.Op <> 43) || srcOff < 0 || srcLen < 0 || srcOff > src.Length - srcLen then
        refuse InvalidParameter
    else
        v.Busy <- true
        let reply =
            if not (alive b) then refuse VolumeDismounted
            else
                let index = findToken b r.Handle
                if index < 0 then refuse InvalidHandle
                else
                    let t = b.Tokens.[index]
                    let o = t.Target
                    if r.Op = 4 then
                        let atEnd = r.Flag || r.Offset = MinusOne || not (hasAny t.Rights WriteData)
                        if t.Cleaned then refuse FileClosed
                        elif isFolderOpen o then refuse InvalidDeviceRequest
                        elif not (hasAny t.Rights (WriteData ||| AppendData)) then refuse AccessDenied
                        elif not atEnd && r.Offset > MaxOffset then refuse InvalidParameter
                        else
                            answer (act v (fun () -> alive b) (srcLen > 0) (fun w ->
                                let size = streamSize w o.File o.Stream
                                let offset = if atEnd then size else int64 r.Offset
                                need w (offset <= int64 MaxOffset - int64 srcLen) InvalidParameter
                                if srcLen > 0 then
                                    need w (not (streamImaged v o.Stream)) UserMappedFile
                                    yieldWrite w o
                                    checkLocks w o r offset (int64 srcLen) true
                                if srcLen > 0 && not (failed w) then
                                    writeSliceToCow w o.Stream offset src srcOff srcLen
                                    invalidateCachedRange v o.Stream offset (offset + int64 srcLen)
                                    touchData w o (offset + int64 srcLen > size)
                                    v.Stats.ZeroCopyWrites <- v.Stats.ZeroCopyWrites + 1L
                                    v.Stats.ZeroCopyBytesWritten <- v.Stats.ZeroCopyBytesWritten + int64 srcLen
                                let finish = if srcLen = 0 || failed w then size else offset + int64 srcLen
                                let after = if finish > size then finish else size
                                { noReply with Information = uint32 srcLen; Size = uint64 after }))
                    else
                        if r.Access <> PinWritable || not (hasAll t.Rights (pinRights PinWritable)) then refuse AccessDenied
                        elif findPin v t PinWritable < 0 then refuse NotMappedView
                        elif r.Offset > MaxOffset then refuse InvalidParameter
                        else
                            answer (act v (fun () -> alive b) true (fun w ->
                                let size = streamSize w o.File o.Stream
                                let offset = int64 r.Offset
                                let left = if offset < size then size - offset else 0L
                                let count = if left < int64 srcLen then int left else srcLen
                                if count > 0 && not (failed w) then
                                    writeSliceToCow w o.Stream offset src srcOff count
                                    invalidateCachedRange v o.Stream offset (offset + int64 count)
                                    touchData w o false
                                    v.Stats.ZeroCopyWrites <- v.Stats.ZeroCopyWrites + 1L
                                    v.Stats.ZeroCopyBytesWritten <- v.Stats.ZeroCopyBytesWritten + int64 count
                                { noReply with Information = uint32 count; Size = uint64 size }))
        settle v
        v.Busy <- false
        if b.Revoked then refuse VolumeDismounted else reply

#if !HOST_TEST
let private copyKPtrIntoBytes (src: KPtr) (dst: byte[]) (dstOff: int) (count: int) : unit =
    let mutable i = 0
    let n8 = count &&& ~~~7
    while i < n8 do
        let w = kRd64 src (i * 1<bytes>)
        dst.[dstOff + i]     <- byte (w &&& 0xFFL)
        dst.[dstOff + i + 1] <- byte ((w >>> 8) &&& 0xFFL)
        dst.[dstOff + i + 2] <- byte ((w >>> 16) &&& 0xFFL)
        dst.[dstOff + i + 3] <- byte ((w >>> 24) &&& 0xFFL)
        dst.[dstOff + i + 4] <- byte ((w >>> 32) &&& 0xFFL)
        dst.[dstOff + i + 5] <- byte ((w >>> 40) &&& 0xFFL)
        dst.[dstOff + i + 6] <- byte ((w >>> 48) &&& 0xFFL)
        dst.[dstOff + i + 7] <- byte ((w >>> 56) &&& 0xFFL)
        i <- i + 8
    while i < count do
        dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>))
        i <- i + 1

/// Kernel direct shared-window read (Op 3 / Op 42) writing cached 4 KiB pages straight
/// into raw shared window KPtr using bulk kCopyArrayBytes (0 intermediate 2 MiB byte[]).
let dispatchReadIntoKPtr (client: Client) (r: Request) (dst: KPtr) (dstCap: int) : Reply =
    let v = client.Owner
    let b = client.Bound
    if v.Busy then refuse Retry
    elif kIsNull dst || (r.Op <> 3 && r.Op <> 42) || r.Length < 0 || r.Offset > MaxOffset || dstCap < 0 then
        refuse InvalidParameter
    else
        v.Busy <- true
        let reply =
            if not (alive b) then refuse VolumeDismounted
            else
                let index = findToken b r.Handle
                if index < 0 then refuse InvalidHandle
                else
                    let t = b.Tokens.[index]
                    let o = t.Target
                    let allowed =
                        if r.Op = 3 then
                            if t.Cleaned then FileClosed
                            elif isFolderOpen o then InvalidDeviceRequest
                            elif not (hasAny t.Rights ReadData) then AccessDenied
                            else 0u
                        else
                            if not (hasAll t.Rights (pinRights r.Access)) then AccessDenied
                            elif findPin v t r.Access < 0 then NotMappedView
                            else 0u
                    if allowed <> 0u then refuse allowed
                    else
                        let want = if r.Length < dstCap then r.Length else dstCap
                        answer (act v (fun () -> alive b) false (fun w ->
                            if r.Op = 3 then
                                yieldTo w o.Serial (fun x -> x.Lender.Stream = o.Stream && x.Level <> LevelFilter) ToLevelTwo false
                                checkLocks w o r (int64 r.Offset) (int64 want) false
                            let size = streamSize w o.File o.Stream
                            let off = int64 r.Offset
                            let ended = want > 0 && off >= size
                            if failed w || want = 0 || ended then
                                { noReply with Status = (if ended then EndOfFile else 0u); Information = 0u; Size = uint64 size }
                            else
                                let left = size - off
                                let total = if left < int64 want then int left else want
                                let firstP = off / int64 PageCacheBytes
                                let lastP = (off + int64 (total - 1)) / int64 PageCacheBytes
                                prefetchMissingRun w o.Stream size firstP (int (lastP - firstP + 1L))
                                let mutable pos = 0
                                while pos < total && not (failed w) do
                                    let cur = off + int64 pos
                                    let pageIdx = cur / int64 PageCacheBytes
                                    let inPage = int (cur % int64 PageCacheBytes)
                                    let takeN = min (PageCacheBytes - inPage) (total - pos)
                                    match getOrLoadPage w o.Stream size pageIdx with
                                    | None -> fail w UnexpectedIoError
                                    | Some page ->
                                        kCopyArrayBytes (kAdd dst (pos * 1<bytes>)) page.Data inPage takeN
                                        pos <- pos + takeN
                                if not (failed w) then
                                    v.Stats.ZeroCopyReads <- v.Stats.ZeroCopyReads + 1L
                                    v.Stats.ZeroCopyBytesRead <- v.Stats.ZeroCopyBytesRead + int64 total
                                    v.Stats.IntermediateCopiesAvoided <- v.Stats.IntermediateCopiesAvoided + 1L
                                { noReply with Information = uint32 total; Size = uint64 size }))
        settle v
        v.Busy <- false
        if b.Revoked then refuse VolumeDismounted else reply

/// Kernel direct shared-window write (Op 4 / Op 43) streaming 4056-byte CowFs extents
/// directly from raw shared window KPtr via 64-bit word loads (0 2 MiB heap spike).
let dispatchWriteFromKPtr (client: Client) (r: Request) (src: KPtr) (srcLen: int) : Reply =
    let v = client.Owner
    let b = client.Bound
    if v.Busy then refuse Retry
    elif kIsNull src || (r.Op <> 4 && r.Op <> 43) || srcLen < 0 then refuse InvalidParameter
    else
        let streamKPtr (w: Work) (streamId: int64) (offset: int64) (count: int) : unit =
            let mutable pos = 0
            let mutable scratch : byte[] = [||]
            while pos < count && not (failed w) do
                let n = min WriteStreamChunk (count - pos)
                let chunk =
                    if n = WriteStreamChunk then
                        if scratch.Length <> WriteStreamChunk then scratch <- Array.zeroCreate<byte> WriteStreamChunk
                        copyKPtrIntoBytes (kAdd src (pos * 1<bytes>)) scratch 0 n
                        scratch
                    else
                        let tail = Array.zeroCreate<byte> n
                        copyKPtrIntoBytes (kAdd src (pos * 1<bytes>)) tail 0 n
                        tail
                take w () (CowFs.writeStream w.Tx streamId (offset + int64 pos) chunk)
                pos <- pos + n
            if not (failed w) then
                v.Stats.IntermediateCopiesAvoided <- v.Stats.IntermediateCopiesAvoided + 1L
        v.Busy <- true
        let reply =
            if not (alive b) then refuse VolumeDismounted
            else
                let index = findToken b r.Handle
                if index < 0 then refuse InvalidHandle
                else
                    let t = b.Tokens.[index]
                    let o = t.Target
                    if r.Op = 4 then
                        let atEnd = r.Flag || r.Offset = MinusOne || not (hasAny t.Rights WriteData)
                        if t.Cleaned then refuse FileClosed
                        elif isFolderOpen o then refuse InvalidDeviceRequest
                        elif not (hasAny t.Rights (WriteData ||| AppendData)) then refuse AccessDenied
                        elif not atEnd && r.Offset > MaxOffset then refuse InvalidParameter
                        else
                            answer (act v (fun () -> alive b) (srcLen > 0) (fun w ->
                                let size = streamSize w o.File o.Stream
                                let offset = if atEnd then size else int64 r.Offset
                                need w (offset <= int64 MaxOffset - int64 srcLen) InvalidParameter
                                if srcLen > 0 then
                                    need w (not (streamImaged v o.Stream)) UserMappedFile
                                    yieldWrite w o
                                    checkLocks w o r offset (int64 srcLen) true
                                if srcLen > 0 && not (failed w) then
                                    streamKPtr w o.Stream offset srcLen
                                    invalidateCachedRange v o.Stream offset (offset + int64 srcLen)
                                    touchData w o (offset + int64 srcLen > size)
                                    v.Stats.ZeroCopyWrites <- v.Stats.ZeroCopyWrites + 1L
                                    v.Stats.ZeroCopyBytesWritten <- v.Stats.ZeroCopyBytesWritten + int64 srcLen
                                let finish = if srcLen = 0 || failed w then size else offset + int64 srcLen
                                let after = if finish > size then finish else size
                                { noReply with Information = uint32 srcLen; Size = uint64 after }))
                    else
                        if r.Access <> PinWritable || not (hasAll t.Rights (pinRights PinWritable)) then refuse AccessDenied
                        elif findPin v t PinWritable < 0 then refuse NotMappedView
                        elif r.Offset > MaxOffset then refuse InvalidParameter
                        else
                            answer (act v (fun () -> alive b) true (fun w ->
                                let size = streamSize w o.File o.Stream
                                let offset = int64 r.Offset
                                let left = if offset < size then size - offset else 0L
                                let count = if left < int64 srcLen then int left else srcLen
                                if count > 0 && not (failed w) then
                                    streamKPtr w o.Stream offset count
                                    invalidateCachedRange v o.Stream offset (offset + int64 count)
                                    touchData w o false
                                    v.Stats.ZeroCopyWrites <- v.Stats.ZeroCopyWrites + 1L
                                    v.Stats.ZeroCopyBytesWritten <- v.Stats.ZeroCopyBytesWritten + int64 count
                                { noReply with Information = uint32 count; Size = uint64 size }))
        settle v
        v.Busy <- false
        if b.Revoked then refuse VolumeDismounted else reply
#endif

let private pinKindForProtection (prot: SectionProtection) : uint32 =
    match prot with
    | SectionReadOnly -> 0u
    | SectionCopyOnWrite -> 0u
    | SectionExecuteRead -> PinImage
    | SectionReadWrite -> PinWritable

/// Zero-copy NtMapViewOfSection fast-path for file-backed sections (RO, COW, RX image, RW).
/// Directly maps pinned cached file pages into the view without reading+copying into
/// private RAM. Multiple views / processes share the exact same CachedPage instances
/// (0 copies on map); COW views allocate private pages lazily only on write fault.
let mapViewOfSection (client: Client) (handle: uint64) (fileOffset: int64) (viewSize: int64)
                     (protection: SectionProtection) : Result<MappedSectionView, uint32> =
    let v = client.Owner
    let b = client.Bound
    if v.Busy then Error Retry
    elif fileOffset < 0L || (fileOffset % int64 PageCacheBytes) <> 0L || viewSize < 0L then
        Error InvalidParameter
    else
        v.Busy <- true
        let outcome =
            if not (alive b) then Error VolumeDismounted
            else
                reap v |> ignore
                let index = findToken b handle
                if index < 0 then Error InvalidHandle
                else
                    let t = b.Tokens.[index]
                    let o = t.Target
                    let kind = pinKindForProtection protection
                    let writable = kind = PinWritable
                    let image = kind = PinImage
                    if isFolderOpen o then Error InvalidFileForSection
                    elif not (hasAll t.Rights (pinRights kind)) then Error AccessDenied
                    else
                        let res =
                            act v (fun () -> alive b) writable (fun w ->
                                let size = streamSize w o.File o.Stream
                                let wanted = if viewSize = 0L then size - fileOffset else viewSize
                                need w (wanted > 0L) MappedFileSizeZero
                                need w (fileOffset <= size) InvalidParameter
                                need w (writable || fileOffset + wanted <= size) SectionTooBig
                                if image then
                                    need w (not o.LinkDoomed && not o.StreamDoomed) DeletePending
                                    need w (not (anyPin v (fun p -> p.Body.Stream = o.Stream && p.Kind = PinWritable))) SharingViolation
                                if writable then
                                    need w (not (streamImaged v o.Stream)) SharingViolation
                                    yieldWrite w o
                                else
                                    yieldTo w o.Serial (fun x -> x.Lender.Stream = o.Stream && x.Level <> LevelFilter) ToLevelTwo false
                                let finalSize =
                                    if writable && fileOffset + wanted > size then
                                        let next = fileOffset + wanted
                                        resizeStream w o.Stream next
                                        touchData w o true
                                        next
                                    else size
                                let pageCount = int ((wanted + int64 PageCacheBytes - 1L) / int64 PageCacheBytes)
                                let firstPage = fileOffset / int64 PageCacheBytes
                                prefetchMissingRun w o.Stream finalSize firstPage pageCount
                                let pages = Array.zeroCreate<CachedPage> pageCount
                                let mutable i = 0
                                while i < pageCount && not (failed w) do
                                    match getOrLoadPage w o.Stream finalSize (firstPage + int64 i) with
                                    | None -> fail w UnexpectedIoError
                                    | Some pg ->
                                        pages.[i] <- pg
                                        i <- i + 1
                                (wanted, pages))
                        match res with
                        | Error st -> Error st
                        | Ok (wanted, pages) ->
                            // Pin the section in v.Pins and pin every cached page so it cannot be evicted.
                            let pi = findPin v t kind
                            if pi < 0 then v.Pins.Add { Grip = t.Value; Body = o; Kind = kind; Times = 1 }
                            else v.Pins.[pi].Times <- v.Pins.[pi].Times + 1
                            for i = 0 to pages.Length - 1 do
                                pages.[i].PinCount <- pages.[i].PinCount + 1
                            v.Stats.SectionMapsFastPath <- v.Stats.SectionMapsFastPath + 1L
                            v.Stats.SectionSharedPagesMapped <- v.Stats.SectionSharedPagesMapped + int64 pages.Length
                            v.Stats.IntermediateCopiesAvoided <- v.Stats.IntermediateCopiesAvoided + int64 pages.Length
                            let view : MappedSectionView =
                                { Handle = handle
                                  StreamId = o.Stream
                                  PinKind = kind
                                  FileOffset = fileOffset
                                  ViewSize = wanted
                                  Protection = protection
                                  PageCount = pages.Length
                                  SharedPages = pages
                                  PrivatePages = Array.create pages.Length None
                                  CopyBytesOnMap = 0L
                                  CowFaultCount = 0
                                  Active = true
#if !HOST_TEST
                                  KernelRegion = None
#endif
                                }
                            Ok view
        settle v
        v.Busy <- false
        if b.Revoked then Error VolumeDismounted else outcome

/// Zero-copy read from a mapped section view returning direct slices into either the
/// shared cached pages or any lazily COW-privatized page (0 copies).
let readSectionView (view: MappedSectionView) (viewOffset: int64) (length: int) : Result<PageSlice[], uint32> =
    if not view.Active then Error NotMappedView
    elif viewOffset < 0L || length < 0 || viewOffset > view.ViewSize then Error InvalidParameter
    elif length = 0 || viewOffset = view.ViewSize then Ok [||]
    else
        let avail = view.ViewSize - viewOffset
        let total = if avail < int64 length then int avail else length
        let slices = ResizeArray<PageSlice>()
        let mutable pos = 0
        while pos < total do
            let cur = viewOffset + int64 pos
            let pIdx = int (cur / int64 PageCacheBytes)
            let inPage = int (cur % int64 PageCacheBytes)
            let takeN = min (PageCacheBytes - inPage) (total - pos)
            match view.PrivatePages.[pIdx] with
            | Some priv ->
                slices.Add { PageId = 0UL; Data = priv; Offset = inPage; Length = takeN }
            | None ->
                let shared = view.SharedPages.[pIdx]
                slices.Add { PageId = shared.PageId; Data = shared.Data; Offset = inPage; Length = takeN }
            pos <- pos + takeN
        Ok (slices.ToArray ())

/// Write into a mapped section view.
/// - SectionReadOnly / SectionExecuteRead: denied (AccessDenied).
/// - SectionCopyOnWrite: lazily privatizes ONLY touched pages, preserving shared cached
///   pages untouched for all other views/processes.
/// - SectionReadWrite: writes directly into shared cached page(s).
let writeSectionView (client: Client) (view: MappedSectionView) (viewOffset: int64) (data: byte[]) : Result<int, uint32> =
    if not view.Active then Error NotMappedView
    elif viewOffset < 0L || viewOffset > view.ViewSize then Error InvalidParameter
    else
        match view.Protection with
        | SectionReadOnly | SectionExecuteRead -> Error AccessDenied
        | SectionCopyOnWrite ->
            let avail = view.ViewSize - viewOffset
            let total = if avail < int64 data.Length then int avail else data.Length
            let mutable pos = 0
            while pos < total do
                let cur = viewOffset + int64 pos
                let pIdx = int (cur / int64 PageCacheBytes)
                let inPage = int (cur % int64 PageCacheBytes)
                let takeN = min (PageCacheBytes - inPage) (total - pos)
                let target =
                    match view.PrivatePages.[pIdx] with
                    | Some priv -> priv
                    | None ->
                        // COW fault: allocate ONE private 4 KiB page and copy only this page.
                        let priv = Array.zeroCreate<byte> PageCacheBytes
                        Array.blit view.SharedPages.[pIdx].Data 0 priv 0 PageCacheBytes
                        view.PrivatePages.[pIdx] <- Some priv
                        view.CowFaultCount <- view.CowFaultCount + 1
                        client.Owner.Stats.SectionCowFaults <- client.Owner.Stats.SectionCowFaults + 1L
                        priv
                Array.blit data pos target inPage takeN
                pos <- pos + takeN
            Ok total
        | SectionReadWrite ->
            let avail = view.ViewSize - viewOffset
            let total = if avail < int64 data.Length then int avail else data.Length
            let mutable pos = 0
            while pos < total do
                let cur = viewOffset + int64 pos
                let pIdx = int (cur / int64 PageCacheBytes)
                let inPage = int (cur % int64 PageCacheBytes)
                let takeN = min (PageCacheBytes - inPage) (total - pos)
                let shared = view.SharedPages.[pIdx]
                Array.blit data pos shared.Data inPage takeN
                shared.Generation <- shared.Generation + 1UL
                pos <- pos + takeN
            Ok total

/// Unmap a zero-copy section view, releasing cached page pins and stream pins.
let unmapViewOfSection (client: Client) (view: MappedSectionView) : uint32 =
    if not view.Active then NotMappedView
    else
        let v = client.Owner
        let b = client.Bound
        if v.Busy then Retry
        else
            v.Busy <- true
            view.Active <- false
            for i = 0 to view.SharedPages.Length - 1 do
                let pg = view.SharedPages.[i]
                if pg.PinCount > 0 then pg.PinCount <- pg.PinCount - 1
            for i = 0 to view.PrivatePages.Length - 1 do
                view.PrivatePages.[i] <- None
#if !HOST_TEST
            match view.KernelRegion with
            | Some sr ->
                UserProcess.releaseSharedRegion sr
                view.KernelRegion <- None
            | None -> ()
#endif
            let index = findToken b view.Handle
            let status =
                if index < 0 then 0u
                else
                    let t = b.Tokens.[index]
                    let pi = findPin v t view.PinKind
                    if pi >= 0 then
                        let p = v.Pins.[pi]
                        p.Times <- p.Times - 1
                        if p.Times = 0 then v.Pins.RemoveAt pi
                    0u
            settle v
            v.Busy <- false
            status

#if !HOST_TEST
/// Map a zero-copy file-backed MappedSectionView directly into a Ring-3 UserProcess
/// address space using a shared, strict-W^X UserProcess.SharedRegion so multiple
/// NT processes share the exact same physical RAM frames with 0 copies.
let mapSectionIntoProcess (owner: UserProcess.Domain) (proc: UserProcess.UserProc)
                          (view: MappedSectionView) (userVa: int64) : Result<int, UserProcess.UserProcessError> =
    if not view.Active || view.PageCount <= 0 then Error UserProcess.NotFound
    else
        let regionRes =
            match view.KernelRegion with
            | Some sr -> Ok sr
            | None ->
                match UserProcess.createSharedRegion owner view.PageCount with
                | Error e -> Error e
                | Ok sr ->
                    for p = 0 to view.PageCount - 1 do
                        let dst = sr.Frames.[p]
                        if not (kIsNull dst) then
                            kCopyArrayBytes dst view.SharedPages.[p].Data 0 PageCacheBytes
                    if view.Protection = SectionReadOnly || view.Protection = SectionExecuteRead || view.Protection = SectionCopyOnWrite then
                        sr.Sealed <- true
                    view.KernelRegion <- Some sr
                    Ok sr
        match regionRes with
        | Error e -> Error e
        | Ok sr ->
            let perm =
                match view.Protection with
                | SectionExecuteRead -> UserProcess.PagePerm.ExecRead
                | SectionReadWrite -> UserProcess.PagePerm.ReadWrite
                | SectionReadOnly | SectionCopyOnWrite -> UserProcess.PagePerm.ReadOnly
            UserProcess.mapSharedRegion proc sr userVa 0 view.PageCount perm

let unmapSectionFromProcess (proc: UserProcess.UserProc) (userVa: int64) : Result<unit, UserProcess.UserProcessError> =
    UserProcess.unmapSharedRegion proc userVa
#endif

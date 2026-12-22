module HvFs

// ============================================================================
// Pure-F# FUSE-over-virtio-fs (device ID 26) backend dispatcher.
//
// Wire layout follows VirtIO 1.2/1.3 §5.11 (virtio_fs_config) and Linux v7.0
// include/uapi/linux/fuse.h (FUSE protocol 7.31 baseline).
//
// Zero ambient filesystem authority and zero process-heap pointers in module
// mutables: all inode, handle, and negotiation state lives inside an explicit
// Mount value backed by one of two capability-scoped sources:
//   1. VfsScopeMount  - backed by a live VfsScope.Grant (RO or RW, quotas,
//                       immediate revocation via VfsScope.revoke -> -ESTALE).
//   2. ClosureRoMount - immutable allowlist of store paths (e.g. Packages/1
//                       -> guest /nix/store); ungranted paths are invisible
//                       (-ENOENT) and every mutating op fails closed (-EROFS).
// ============================================================================

[<Literal>]
let VIRTIO_ID_FS = 26

[<Literal>]
let VIRTIO_FS_TAG_LEN = 36

[<Literal>]
let VIRTIO_FS_CONFIG_LEN = 40

[<Literal>]
let FUSE_KERNEL_VERSION = 7u

[<Literal>]
let FUSE_KERNEL_MINOR_VERSION = 31u

[<Literal>]
let FUSE_ROOT_ID = 1UL

[<Literal>]
let FUSE_IN_HEADER_SIZE = 40

[<Literal>]
let FUSE_OUT_HEADER_SIZE = 16

[<Literal>]
let maxIoBytes = 65536

[<Literal>]
let maxRequestBytes = 65616 // FUSE_IN_HEADER_SIZE + sizeof(fuse_write_in) + maxIoBytes

[<Literal>]
let maxFileBytes = 16777216 // 16 MiB defensive cap for RMW buffer assembly

[<Literal>]
let maxNodes = 256

[<Literal>]
let maxHandles = 64

[<Literal>]
let maxSegmentLen = 56

// Standard FUSE opcodes (Linux include/uapi/linux/fuse.h)
[<Literal>]
let FUSE_LOOKUP = 1u
[<Literal>]
let FUSE_FORGET = 2u
[<Literal>]
let FUSE_GETATTR = 3u
[<Literal>]
let FUSE_MKDIR = 9u
[<Literal>]
let FUSE_UNLINK = 10u
[<Literal>]
let FUSE_RMDIR = 11u
[<Literal>]
let FUSE_RENAME = 12u
[<Literal>]
let FUSE_OPEN = 14u
[<Literal>]
let FUSE_READ = 15u
[<Literal>]
let FUSE_WRITE = 16u
[<Literal>]
let FUSE_STATFS = 17u
[<Literal>]
let FUSE_RELEASE = 18u
[<Literal>]
let FUSE_FLUSH = 25u
[<Literal>]
let FUSE_INIT = 26u
[<Literal>]
let FUSE_OPENDIR = 27u
[<Literal>]
let FUSE_READDIR = 28u
[<Literal>]
let FUSE_RELEASEDIR = 29u
[<Literal>]
let FUSE_CREATE = 35u

// Standard negated Linux errnos
[<Literal>]
let ENOENT = -2
[<Literal>]
let EIO = -5
[<Literal>]
let EBADF = -9
[<Literal>]
let EACCES = -13
[<Literal>]
let EEXIST = -17
[<Literal>]
let ENOTDIR = -20
[<Literal>]
let EISDIR = -21
[<Literal>]
let EINVAL = -22
[<Literal>]
let ENOSPC = -28
[<Literal>]
let EROFS = -30
[<Literal>]
let ENAMETOOLONG = -36
[<Literal>]
let ENOSYS = -38
[<Literal>]
let ENOTEMPTY = -39
[<Literal>]
let ESTALE = -116

// POSIX mode & dirent type constants
[<Literal>]
let private S_IFDIR = 0o040000u
[<Literal>]
let private S_IFREG = 0o100000u
[<Literal>]
let private DT_DIR = 4u
[<Literal>]
let private DT_REG = 8u

// POSIX open(2) flags relevant to write intent
[<Literal>]
let private O_ACCMODE = 0x3u
[<Literal>]
let private O_WRONLY = 0x1u
[<Literal>]
let private O_RDWR = 0x2u
[<Literal>]
let private O_TRUNC = 0x200u
[<Literal>]
let private O_APPEND = 0x400u

// Fixed wire struct sizes
[<Literal>]
let private FUSE_ATTR_SIZE = 88
[<Literal>]
let private FUSE_ENTRY_OUT_SIZE = 128
[<Literal>]
let private FUSE_ATTR_OUT_SIZE = 104
[<Literal>]
let private FUSE_OPEN_OUT_SIZE = 16
[<Literal>]
let private FUSE_WRITE_OUT_SIZE = 8
[<Literal>]
let private FUSE_STATFS_OUT_SIZE = 80
[<Literal>]
let private FUSE_INIT_OUT_SIZE = 64
[<Literal>]
let private FUSE_DIRENT_HEADER_SIZE = 24
[<Literal>]
let private FUSE_FORGET_IN_SIZE = 8
[<Literal>]
let private FUSE_MKDIR_IN_SIZE = 8
[<Literal>]
let private FUSE_RENAME_IN_SIZE = 8
[<Literal>]
let private FUSE_OPEN_IN_SIZE = 8
[<Literal>]
let private FUSE_CREATE_IN_SIZE = 16
[<Literal>]
let private FUSE_READ_IN_SIZE = 40
[<Literal>]
let private FUSE_WRITE_IN_SIZE = 40
[<Literal>]
let private FUSE_RELEASE_IN_SIZE = 24
[<Literal>]
let private FUSE_FLUSH_IN_SIZE = 24
[<Literal>]
let private FUSE_INIT_IN_MIN_SIZE = 16

[<Struct>]
type FuseInHeader = {
    Len: uint32
    Opcode: uint32
    Unique: uint64
    NodeId: uint64
    Uid: uint32
    Gid: uint32
    Pid: uint32
    Padding: uint32
}

[<Struct>]
type FuseOutHeader = {
    Len: uint32
    Error: int
    Unique: uint64
}

/// Immutable entry in a ClosureRoMount allowlist (e.g. StorePath "abc123-gcc-14/bin/gcc").
type ClosureEntry = {
    StorePath: string
    Size: int64
    ReadAll: unit -> byte[] option
}

type private NodeSlot = {
    mutable InUse: bool
    mutable NodeId: uint64
    mutable Generation: uint64
    mutable Path: string
    mutable IsDir: bool
    mutable Lookups: uint64
}

type private HandleSlot = {
    mutable InUse: bool
    mutable Fh: uint64
    mutable NodeId: uint64
    mutable IsDir: bool
    mutable Flags: uint32
    mutable Writable: bool
}

type private ClosureFile = {
    Path: string
    Size: int64
    ReadAll: unit -> byte[] option
}

type private ClosureDir = {
    Path: string
    ChildNames: string[]
    ChildIsDir: bool[]
    ChildSizes: int64[]
}

type private Backend =
    | ScopeBackend of VfsScope.Grant
    | ClosureBackend of ClosureDir[] * ClosureFile[]

type Mount = private {
    Backend: Backend
    Nodes: NodeSlot[]
    Handles: HandleSlot[]
    mutable NextNodeId: uint64
    mutable NextGeneration: uint64
    mutable NextFh: uint64
    mutable Initialized: bool
    mutable NegotiatedMinor: uint32
    mutable MaxWrite: uint32
}

// ============================================================================
// Pure little-endian wire helpers (no BCL BitConverter/Encoding dependency)
// ============================================================================

let private readU16LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off] ||| (uint32 buf.[off + 1] <<< 8)

let private writeU16LE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)

let private readU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private writeU32LE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private readI32LE (buf: byte[]) (off: int) : int =
    int (readU32LE buf off)

let private writeI32LE (buf: byte[]) (off: int) (v: int) : unit =
    writeU32LE buf off (uint32 v)

let private readU64LE (buf: byte[]) (off: int) : uint64 =
    uint64 (readU32LE buf off) ||| (uint64 (readU32LE buf (off + 4)) <<< 32)

let private writeU64LE (buf: byte[]) (off: int) (v: uint64) : unit =
    writeU32LE buf off (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32LE buf (off + 4) (uint32 (v >>> 32))

let private cloneBytes (src: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> src.Length
    for i = 0 to src.Length - 1 do
        out.[i] <- src.[i]
    out

let private align8 (n: int) : int =
    (n + 7) &&& ~~~7

let private encodeUtf8Char (code: int) (dst: byte[]) (pos: int) : int =
    if code < 0x80 then
        dst.[pos] <- byte code
        pos + 1
    elif code < 0x800 then
        dst.[pos] <- byte (0xC0 ||| (code >>> 6))
        dst.[pos + 1] <- byte (0x80 ||| (code &&& 0x3F))
        pos + 2
    else
        dst.[pos] <- byte (0xE0 ||| (code >>> 12))
        dst.[pos + 1] <- byte (0x80 ||| ((code >>> 6) &&& 0x3F))
        dst.[pos + 2] <- byte (0x80 ||| (code &&& 0x3F))
        pos + 3

let private utf8CharByteLen (code: int) : int =
    if code < 0x80 then 1
    elif code < 0x800 then 2
    else 3

let private copyAsciiName (name: string) (dst: byte[]) (off: int) : unit =
    for i = 0 to name.Length - 1 do
        dst.[off + i] <- byte (int name.[i])

let private parseNulString (buf: byte[]) (start: int) (endPos: int) : Result<struct (string * int), int> =
    if start >= endPos then
        Error EINVAL
    else
        let mutable pos = start
        let mutable foundNul = false
        let mutable bad = false
        while pos < endPos && not foundNul && not bad do
            let b = int buf.[pos]
            if b = 0 then
                foundNul <- true
            elif b < 32 || b >= 127 then
                bad <- true
            else
                pos <- pos + 1
        if bad then
            Error EINVAL
        elif not foundNul then
            Error EINVAL
        else
            let len = pos - start
            if len = 0 then
                Error EINVAL
            elif len > maxSegmentLen then
                Error ENAMETOOLONG
            else
                let chars = Array.zeroCreate<char> len
                for i = 0 to len - 1 do
                    chars.[i] <- char (int buf.[start + i])
                Ok (struct (System.String(chars), pos + 1))

// ============================================================================
// VirtIO-fs device configuration codec (40 bytes)
// ============================================================================

/// Encode virtio_fs_config (36-byte NUL-padded UTF-8 tag + 4-byte LE num_request_queues).
/// Returns None if the tag exceeds 36 UTF-8 bytes or contains NUL, control (<0x20),
/// or DEL (0x7F) characters, or if a UTF-16 surrogate code unit is present.
let tryEncodeFsConfig (tag: string) (numRequestQueues: uint32) : byte[] option =
    let mutable byteLen = 0
    let mutable ok = true
    let mutable i = 0
    while ok && i < tag.Length do
        let c = int tag.[i]
        if c < 0x20 || c = 0x7F || (c >= 0xD800 && c <= 0xDFFF) then
            ok <- false
        else
            let clen = utf8CharByteLen c
            if byteLen + clen > VIRTIO_FS_TAG_LEN then
                ok <- false
            else
                byteLen <- byteLen + clen
        i <- i + 1
    if not ok then
        None
    else
        let out = Array.zeroCreate<byte> VIRTIO_FS_CONFIG_LEN
        let mutable pos = 0
        for j = 0 to tag.Length - 1 do
            pos <- encodeUtf8Char (int tag.[j]) out pos
        writeU32LE out VIRTIO_FS_TAG_LEN numRequestQueues
        Some out

/// Encode virtio_fs_config, raising on invalid tag.
let encodeFsConfig (tag: string) (numRequestQueues: uint32) : byte[] =
    match tryEncodeFsConfig tag numRequestQueues with
    | Some cfg -> cfg
    | None -> failwith "HvFs.encodeFsConfig: invalid virtio-fs tag"

// ============================================================================
// FUSE header codecs
// ============================================================================

let encodeInHeader (h: FuseInHeader) : byte[] =
    let out = Array.zeroCreate<byte> FUSE_IN_HEADER_SIZE
    writeU32LE out 0 h.Len
    writeU32LE out 4 h.Opcode
    writeU64LE out 8 h.Unique
    writeU64LE out 16 h.NodeId
    writeU32LE out 24 h.Uid
    writeU32LE out 28 h.Gid
    writeU32LE out 32 h.Pid
    writeU32LE out 36 h.Padding
    out

let tryDecodeInHeader (buf: byte[]) : FuseInHeader option =
    if buf.Length < FUSE_IN_HEADER_SIZE then
        None
    else
        Some {
            Len = readU32LE buf 0
            Opcode = readU32LE buf 4
            Unique = readU64LE buf 8
            NodeId = readU64LE buf 16
            Uid = readU32LE buf 24
            Gid = readU32LE buf 28
            Pid = readU32LE buf 32
            Padding = readU32LE buf 36
        }

let encodeOutHeader (len: uint32) (err: int) (unique: uint64) : byte[] =
    let out = Array.zeroCreate<byte> FUSE_OUT_HEADER_SIZE
    writeU32LE out 0 len
    writeI32LE out 4 err
    writeU64LE out 8 unique
    out

let tryDecodeOutHeader (buf: byte[]) : FuseOutHeader option =
    if buf.Length < FUSE_OUT_HEADER_SIZE then
        None
    else
        Some {
            Len = readU32LE buf 0
            Error = readI32LE buf 4
            Unique = readU64LE buf 8
        }

let encodeError (unique: uint64) (err: int) : byte[] =
    encodeOutHeader (uint32 FUSE_OUT_HEADER_SIZE) err unique

let private encodeOkPayload (unique: uint64) (payload: byte[]) : byte[] =
    let total = FUSE_OUT_HEADER_SIZE + payload.Length
    let out = Array.zeroCreate<byte> total
    writeU32LE out 0 (uint32 total)
    writeI32LE out 4 0
    writeU64LE out 8 unique
    for i = 0 to payload.Length - 1 do
        out.[FUSE_OUT_HEADER_SIZE + i] <- payload.[i]
    out

let private encodeOkEmpty (unique: uint64) : byte[] =
    encodeOutHeader (uint32 FUSE_OUT_HEADER_SIZE) 0 unique

// ============================================================================
// Path & flag validation
// ============================================================================

let private validateSingleName (name: string) : Result<string, int> =
    let n = name.Length
    if n = 0 then
        Error EINVAL
    elif n > maxSegmentLen then
        Error ENAMETOOLONG
    elif name = ".." then
        Error EACCES
    elif name = "." then
        Error EINVAL
    else
        let mutable err = 0
        let mutable i = 0
        while err = 0 && i < n do
            let c = int name.[i]
            if c = 47 || c = 92 then // '/' or '\\'
                err <- EACCES
            elif c < 32 || c >= 127 then
                err <- EINVAL
            i <- i + 1
        if err <> 0 then Error err else Ok name

let private joinChildPath (parentPath: string) (name: string) : Result<string, int> =
    match validateSingleName name with
    | Error e -> Error e
    | Ok clean ->
        let joined = if parentPath.Length = 0 then clean else parentPath + "/" + clean
        match VfsScope.validatePath false joined with
        | VfsScope.Ok _ -> Ok joined
        | VfsScope.Err _ -> Error EACCES

let private parentOfPath (path: string) : string =
    if path.Length = 0 then ""
    else
        let mutable lastSlash = -1
        for i = 0 to path.Length - 1 do
            if path.[i] = '/' then lastSlash <- i
        if lastSlash < 0 then ""
        else path.Substring(0, lastSlash)

let private isWriteOpenFlags (flags: uint32) : bool =
    let acc = flags &&& O_ACCMODE
    acc = O_WRONLY || acc = O_RDWR || (flags &&& O_TRUNC) <> 0u || (flags &&& O_APPEND) <> 0u

let private isWritableOpenMode (flags: uint32) : bool =
    let acc = flags &&& O_ACCMODE
    acc = O_WRONLY || acc = O_RDWR

let private hasOverflowU64Add (a: uint64) (b: uint64) : bool =
    a > 0xFFFFFFFFFFFFFFFFUL - b

// ============================================================================
// Mount construction
// ============================================================================

let private makeEmptyMount (backend: Backend) : Mount =
    let nodes = Array.zeroCreate<NodeSlot> maxNodes
    for i = 0 to maxNodes - 1 do
        nodes.[i] <- {
            InUse = false
            NodeId = 0UL
            Generation = 0UL
            Path = ""
            IsDir = false
            Lookups = 0UL
        }
    // Pin root inode (nodeid 1, path "") permanently.
    nodes.[0] <- {
        InUse = true
        NodeId = FUSE_ROOT_ID
        Generation = 1UL
        Path = ""
        IsDir = true
        Lookups = 1UL
    }
    let handles = Array.zeroCreate<HandleSlot> maxHandles
    for i = 0 to maxHandles - 1 do
        handles.[i] <- {
            InUse = false
            Fh = 0UL
            NodeId = 0UL
            IsDir = false
            Flags = 0u
            Writable = false
        }
    {
        Backend = backend
        Nodes = nodes
        Handles = handles
        NextNodeId = 2UL
        NextGeneration = 2UL
        NextFh = 1UL
        Initialized = false
        NegotiatedMinor = FUSE_KERNEL_MINOR_VERSION
        MaxWrite = uint32 maxIoBytes
    }

/// Create a FUSE mount backed by a live VfsScope.Grant.
let createVfsScopeMount (grant: VfsScope.Grant) : Mount =
    makeEmptyMount (ScopeBackend grant)

/// Build an immutable ClosureEntry from an in-memory byte array (defensively copied).
let closureEntryBytes (storePath: string) (data: byte[]) : ClosureEntry =
    let copy = cloneBytes data
    {
        StorePath = storePath
        Size = int64 copy.Length
        ReadAll = fun () -> Some (cloneBytes copy)
    }

/// Build an immutable ClosureEntry backed by a lazy reader callback.
let closureEntryReader (storePath: string) (size: int64) (reader: unit -> byte[] option) : ClosureEntry =
    {
        StorePath = storePath
        Size = size
        ReadAll = reader
    }

let private joinSegs (segs: string[]) (count: int) : string =
    if count <= 0 then ""
    else
        let mutable s = segs.[0]
        for i = 1 to count - 1 do
            s <- s + "/" + segs.[i]
        s

let private findDirIdx (dirs: ResizeArray<string>) (path: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < dirs.Count do
        if dirs.[i] = path then found <- i
        i <- i + 1
    found

let private findFileIdx (files: ResizeArray<ClosureFile>) (path: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < files.Count do
        if files.[i].Path = path then found <- i
        i <- i + 1
    found

let private buildClosureIndex (entries: ClosureEntry[]) : (ClosureDir[] * ClosureFile[]) option =
    let dirPaths = ResizeArray<string>()
    let fileList = ResizeArray<ClosureFile>()
    dirPaths.Add ""
    let mutable ok = true
    let mutable ei = 0
    while ok && ei < entries.Length do
        let entry = entries.[ei]
        if entry.Size < 0L then
            ok <- false
        else
            match VfsScope.validatePath false entry.StorePath with
            | VfsScope.Err _ ->
                ok <- false
            | VfsScope.Ok segs ->
                let fullPath = joinSegs segs segs.Length
                // Reject collision with an existing directory or duplicate file path.
                if findDirIdx dirPaths fullPath >= 0 || findFileIdx fileList fullPath >= 0 then
                    ok <- false
                else
                    // Ensure all ancestor directories exist and don't collide with existing files.
                    let mutable depth = 1
                    while ok && depth < segs.Length do
                        let ancestor = joinSegs segs depth
                        if findFileIdx fileList ancestor >= 0 then
                            ok <- false
                        elif findDirIdx dirPaths ancestor < 0 then
                            dirPaths.Add ancestor
                        depth <- depth + 1
                    if ok then
                        fileList.Add {
                            Path = fullPath
                            Size = entry.Size
                            ReadAll = entry.ReadAll
                        }
        ei <- ei + 1
    if not ok then
        None
    else
        let dirs = Array.zeroCreate<ClosureDir> dirPaths.Count
        for di = 0 to dirPaths.Count - 1 do
            let dirPath = dirPaths.[di]
            let prefix = if dirPath.Length = 0 then "" else dirPath + "/"
            let childNames = ResizeArray<string>()
            let childIsDir = ResizeArray<bool>()
            let childSizes = ResizeArray<int64>()
            // Direct child directories
            for j = 0 to dirPaths.Count - 1 do
                let cand = dirPaths.[j]
                if cand.Length > 0 then
                    let isDirect =
                        if dirPath.Length = 0 then
                            let mutable hasSlash = false
                            for k = 0 to cand.Length - 1 do
                                if cand.[k] = '/' then hasSlash <- true
                            not hasSlash
                        else
                            cand.Length > prefix.Length && cand.StartsWith prefix &&
                            (let rest = cand.Substring prefix.Length
                             let mutable hasSlash = false
                             for k = 0 to rest.Length - 1 do
                                 if rest.[k] = '/' then hasSlash <- true
                             not hasSlash)
                    if isDirect then
                        let name = if dirPath.Length = 0 then cand else cand.Substring prefix.Length
                        childNames.Add name
                        childIsDir.Add true
                        childSizes.Add 0L
            // Direct child files
            for j = 0 to fileList.Count - 1 do
                let f = fileList.[j]
                let cand = f.Path
                let isDirect =
                    if dirPath.Length = 0 then
                        let mutable hasSlash = false
                        for k = 0 to cand.Length - 1 do
                            if cand.[k] = '/' then hasSlash <- true
                        not hasSlash
                    else
                        cand.Length > prefix.Length && cand.StartsWith prefix &&
                        (let rest = cand.Substring prefix.Length
                         let mutable hasSlash = false
                         for k = 0 to rest.Length - 1 do
                             if rest.[k] = '/' then hasSlash <- true
                         not hasSlash)
                if isDirect then
                    let name = if dirPath.Length = 0 then cand else cand.Substring prefix.Length
                    childNames.Add name
                    childIsDir.Add false
                    childSizes.Add f.Size
            dirs.[di] <- {
                Path = dirPath
                ChildNames = childNames.ToArray()
                ChildIsDir = childIsDir.ToArray()
                ChildSizes = childSizes.ToArray()
            }
        Some (dirs, fileList.ToArray())

/// Try to create an immutable read-only closure mount from an explicit allowlist.
/// Rejects invalid/traversal store paths, negative sizes, duplicates, and file/dir collisions.
let tryCreateClosureRoMount (entries: ClosureEntry[]) : Mount option =
    match buildClosureIndex entries with
    | None -> None
    | Some (dirs, files) -> Some (makeEmptyMount (ClosureBackend (dirs, files)))

/// Create an immutable read-only closure mount, raising on invalid allowlist entries.
let createClosureRoMount (entries: ClosureEntry[]) : Mount =
    match tryCreateClosureRoMount entries with
    | Some m -> m
    | None -> failwith "HvFs.createClosureRoMount: invalid closure entry allowlist"

// ============================================================================
// Mount inspection helpers
// ============================================================================

let liveNodeCount (mount: Mount) : int =
    let mutable c = 0
    for i = 0 to mount.Nodes.Length - 1 do
        if mount.Nodes.[i].InUse then c <- c + 1
    c

let liveHandleCount (mount: Mount) : int =
    let mutable c = 0
    for i = 0 to mount.Handles.Length - 1 do
        if mount.Handles.[i].InUse then c <- c + 1
    c

let isInitialized (mount: Mount) : bool =
    mount.Initialized

// ============================================================================
// Backend helpers
// ============================================================================

let private isReadOnly (mount: Mount) : bool =
    match mount.Backend with
    | ClosureBackend _ -> true
    | ScopeBackend grant -> VfsScope.grantRights grant = VfsScope.ReadOnly

let private checkLive (mount: Mount) : Result<unit, int> =
    match mount.Backend with
    | ClosureBackend _ -> Ok ()
    | ScopeBackend grant ->
        if VfsScope.isLive grant then Ok () else Error ESTALE

let private mapScopeError (grant: VfsScope.Grant) (err: VfsScope.ScopeError) : int =
    match err with
    | VfsScope.Revoked -> ESTALE
    | VfsScope.InvalidPath -> EACCES
    | VfsScope.Denied ->
        if not (VfsScope.isLive grant) then ESTALE
        elif VfsScope.grantRights grant = VfsScope.ReadOnly then EROFS
        else EACCES
    | VfsScope.QuotaExceeded -> ENOSPC
    | VfsScope.EntryLimitExceeded -> ENOSPC
    | VfsScope.NotFound -> ENOENT
    | VfsScope.AlreadyExists -> EEXIST
    | VfsScope.IsDirectory -> EISDIR
    | VfsScope.NotDirectory -> ENOTDIR
    | VfsScope.NotEmpty -> ENOTEMPTY
    | VfsScope.BackendError -> EIO

let private findClosureDir (dirs: ClosureDir[]) (path: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < dirs.Length do
        if dirs.[i].Path = path then found <- i
        i <- i + 1
    found

let private findClosureFile (files: ClosureFile[]) (path: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < files.Length do
        if files.[i].Path = path then found <- i
        i <- i + 1
    found

let private backendStat (mount: Mount) (path: string) : Result<struct (bool * int64), int> =
    match mount.Backend with
    | ScopeBackend grant ->
        match VfsScope.stat grant path with
        | VfsScope.Ok s ->
            let isDir = match s.Kind with VfsScope.Dir -> true | VfsScope.File -> false
            Ok (struct (isDir, s.Size))
        | VfsScope.Err e -> Error (mapScopeError grant e)
    | ClosureBackend (dirs, files) ->
        if findClosureDir dirs path >= 0 then
            Ok (struct (true, 0L))
        else
            let fi = findClosureFile files path
            if fi >= 0 then Ok (struct (false, files.[fi].Size))
            else Error ENOENT

let private backendList (mount: Mount) (path: string) : Result<VfsScope.DirEntry[], int> =
    match mount.Backend with
    | ScopeBackend grant ->
        match VfsScope.list grant path with
        | VfsScope.Ok entries -> Ok entries
        | VfsScope.Err e -> Error (mapScopeError grant e)
    | ClosureBackend (dirs, files) ->
        let di = findClosureDir dirs path
        if di < 0 then
            if findClosureFile files path >= 0 then Error ENOTDIR else Error ENOENT
        else
            let d = dirs.[di]
            let out = Array.zeroCreate<VfsScope.DirEntry> d.ChildNames.Length
            for i = 0 to d.ChildNames.Length - 1 do
                out.[i] <- {
                    Name = d.ChildNames.[i]
                    Kind = if d.ChildIsDir.[i] then VfsScope.Dir else VfsScope.File
                    Size = d.ChildSizes.[i]
                }
            Ok out

let private backendReadFile (mount: Mount) (path: string) : Result<byte[], int> =
    match mount.Backend with
    | ScopeBackend grant ->
        match VfsScope.read grant path with
        | VfsScope.Ok data -> Ok data
        | VfsScope.Err e -> Error (mapScopeError grant e)
    | ClosureBackend (dirs, files) ->
        if findClosureDir dirs path >= 0 then
            Error EISDIR
        else
            let fi = findClosureFile files path
            if fi < 0 then
                Error ENOENT
            else
                match files.[fi].ReadAll () with
                | Some data -> Ok data
                | None -> Error EIO

// ============================================================================
// Inode & file-handle tables (bounded, zero heap leaks)
// ============================================================================

let private findNodeSlotById (mount: Mount) (nodeId: uint64) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < mount.Nodes.Length do
        if mount.Nodes.[i].InUse && mount.Nodes.[i].NodeId = nodeId then
            found <- i
        i <- i + 1
    found

let private findNodeSlotByPath (mount: Mount) (path: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < mount.Nodes.Length do
        if mount.Nodes.[i].InUse && mount.Nodes.[i].Path = path then
            found <- i
        i <- i + 1
    found

let private getOrAllocNode (mount: Mount) (path: string) (isDir: bool) : Result<int, int> =
    let existing = findNodeSlotByPath mount path
    if existing >= 0 then
        mount.Nodes.[existing].IsDir <- isDir
        mount.Nodes.[existing].Lookups <- mount.Nodes.[existing].Lookups + 1UL
        Ok existing
    else
        let mutable freeSlot = -1
        let mutable i = 0
        while freeSlot < 0 && i < mount.Nodes.Length do
            if not mount.Nodes.[i].InUse then freeSlot <- i
            i <- i + 1
        if freeSlot < 0 then
            Error ENOSPC
        else
            let nid = mount.NextNodeId
            let gen = mount.NextGeneration
            mount.NextNodeId <- nid + 1UL
            mount.NextGeneration <- gen + 1UL
            mount.Nodes.[freeSlot].InUse <- true
            mount.Nodes.[freeSlot].NodeId <- nid
            mount.Nodes.[freeSlot].Generation <- gen
            mount.Nodes.[freeSlot].Path <- path
            mount.Nodes.[freeSlot].IsDir <- isDir
            mount.Nodes.[freeSlot].Lookups <- 1UL
            Ok freeSlot

let private removeNodeByPath (mount: Mount) (path: string) : unit =
    let idx = findNodeSlotByPath mount path
    if idx >= 0 && mount.Nodes.[idx].NodeId <> FUSE_ROOT_ID then
        mount.Nodes.[idx].InUse <- false
        mount.Nodes.[idx].Path <- ""
        mount.Nodes.[idx].Lookups <- 0UL

let private findHandleSlot (mount: Mount) (fh: uint64) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < mount.Handles.Length do
        if mount.Handles.[i].InUse && mount.Handles.[i].Fh = fh then
            found <- i
        i <- i + 1
    found

let private allocHandle (mount: Mount) (nodeId: uint64) (isDir: bool) (flags: uint32) (writable: bool) : Result<uint64, int> =
    let mutable freeSlot = -1
    let mutable i = 0
    while freeSlot < 0 && i < mount.Handles.Length do
        if not mount.Handles.[i].InUse then freeSlot <- i
        i <- i + 1
    if freeSlot < 0 then
        Error ENOSPC
    else
        let fh = mount.NextFh
        mount.NextFh <- fh + 1UL
        mount.Handles.[freeSlot].InUse <- true
        mount.Handles.[freeSlot].Fh <- fh
        mount.Handles.[freeSlot].NodeId <- nodeId
        mount.Handles.[freeSlot].IsDir <- isDir
        mount.Handles.[freeSlot].Flags <- flags
        mount.Handles.[freeSlot].Writable <- writable
        Ok fh

let private freeHandle (slot: HandleSlot) : unit =
    slot.InUse <- false
    slot.Fh <- 0UL
    slot.NodeId <- 0UL
    slot.IsDir <- false
    slot.Flags <- 0u
    slot.Writable <- false

// ============================================================================
// Wire response encoders
// ============================================================================

let private writeFuseAttr (buf: byte[]) (off: int) (nodeId: uint64) (isDir: bool) (size: int64) (readOnly: bool) : unit =
    let safeSize = if isDir || size < 0L then 0UL else uint64 size
    let blocks = if isDir then 0UL else (safeSize + 511UL) / 512UL
    let mode =
        if isDir then
            if readOnly then S_IFDIR ||| 0o555u else S_IFDIR ||| 0o755u
        else
            if readOnly then S_IFREG ||| 0o444u else S_IFREG ||| 0o644u
    let nlink = if isDir then 2u else 1u
    writeU64LE buf off nodeId
    writeU64LE buf (off + 8) safeSize
    writeU64LE buf (off + 16) blocks
    // atime/mtime/ctime = 0
    writeU32LE buf (off + 60) mode
    writeU32LE buf (off + 64) nlink
    writeU32LE buf (off + 80) 4096u // blksize

let private encodeEntryOut (slot: NodeSlot) (size: int64) (readOnly: bool) : byte[] =
    let buf = Array.zeroCreate<byte> FUSE_ENTRY_OUT_SIZE
    writeU64LE buf 0 slot.NodeId
    writeU64LE buf 8 slot.Generation
    writeU64LE buf 16 1UL // entry_valid (seconds)
    writeU64LE buf 24 1UL // attr_valid (seconds)
    writeFuseAttr buf 40 slot.NodeId slot.IsDir size readOnly
    buf

let private encodeAttrOut (nodeId: uint64) (isDir: bool) (size: int64) (readOnly: bool) : byte[] =
    let buf = Array.zeroCreate<byte> FUSE_ATTR_OUT_SIZE
    writeU64LE buf 0 1UL // attr_valid (seconds)
    writeFuseAttr buf 16 nodeId isDir size readOnly
    buf

let private encodeOpenOut (fh: uint64) : byte[] =
    let buf = Array.zeroCreate<byte> FUSE_OPEN_OUT_SIZE
    writeU64LE buf 0 fh
    buf

let private encodeCreateOut (slot: NodeSlot) (size: int64) (readOnly: bool) (fh: uint64) : byte[] =
    let buf = Array.zeroCreate<byte> (FUSE_ENTRY_OUT_SIZE + FUSE_OPEN_OUT_SIZE)
    writeU64LE buf 0 slot.NodeId
    writeU64LE buf 8 slot.Generation
    writeU64LE buf 16 1UL
    writeU64LE buf 24 1UL
    writeFuseAttr buf 40 slot.NodeId slot.IsDir size readOnly
    writeU64LE buf FUSE_ENTRY_OUT_SIZE fh
    buf

let private encodeWriteOut (written: uint32) : byte[] =
    let buf = Array.zeroCreate<byte> FUSE_WRITE_OUT_SIZE
    writeU32LE buf 0 written
    buf

let private encodeStatfsOut (mount: Mount) : byte[] =
    let buf = Array.zeroCreate<byte> FUSE_STATFS_OUT_SIZE
    let bsize = 4096UL
    let struct (blocks, bfree, files, ffree) =
        match mount.Backend with
        | ClosureBackend (dirs, filesArr) ->
            let mutable totalBytes = 0UL
            for i = 0 to filesArr.Length - 1 do
                if filesArr.[i].Size > 0L then
                    totalBytes <- totalBytes + uint64 filesArr.[i].Size
            let usedBlocks = (totalBytes + bsize - 1UL) / bsize
            let count = uint64 (dirs.Length + filesArr.Length)
            struct (usedBlocks, 0UL, count, 0UL)
        | ScopeBackend grant ->
            let bq = VfsScope.grantByteQuota grant
            let totalBlocks = if bq <= 0L then 0UL else (uint64 bq + bsize - 1UL) / bsize
            let eq = VfsScope.grantEntryQuota grant
            let totalFiles = if eq <= 0 then 0UL else uint64 eq
            let usedNodes = uint64 (liveNodeCount mount)
            let freeFiles = if totalFiles > usedNodes then totalFiles - usedNodes else 0UL
            struct (totalBlocks, totalBlocks, totalFiles, freeFiles)
    writeU64LE buf 0 blocks
    writeU64LE buf 8 bfree
    writeU64LE buf 16 bfree // bavail
    writeU64LE buf 24 files
    writeU64LE buf 32 ffree
    writeU32LE buf 40 (uint32 bsize)
    writeU32LE buf 44 (uint32 maxSegmentLen)
    writeU32LE buf 48 (uint32 bsize)
    buf

let private encodeInitOut (negotiatedMinor: uint32) (maxReadAhead: uint32) (maxWrite: uint32) : byte[] =
    let buf = Array.zeroCreate<byte> FUSE_INIT_OUT_SIZE
    writeU32LE buf 0 FUSE_KERNEL_VERSION
    writeU32LE buf 4 negotiatedMinor
    writeU32LE buf 8 maxReadAhead
    writeU32LE buf 12 0u // flags
    writeU16LE buf 16 16u // max_background
    writeU16LE buf 18 12u // congestion_threshold
    writeU32LE buf 20 maxWrite
    writeU32LE buf 24 1u // time_gran
    writeU16LE buf 28 16u // max_pages (16 * 4K = 64K)
    buf

// ============================================================================
// Opcode handlers
// ============================================================================

let private handleInit (mount: Mount) (req: byte[]) (reqLen: int) (unique: uint64) : byte[] =
    if reqLen < FUSE_IN_HEADER_SIZE + FUSE_INIT_IN_MIN_SIZE then
        encodeError unique EINVAL
    else
        let clientMajor = readU32LE req FUSE_IN_HEADER_SIZE
        let clientMinor = readU32LE req (FUSE_IN_HEADER_SIZE + 4)
        let clientMaxReadAhead = readU32LE req (FUSE_IN_HEADER_SIZE + 8)
        if clientMajor < FUSE_KERNEL_VERSION then
            encodeError unique EINVAL
        elif clientMajor > FUSE_KERNEL_VERSION then
            encodeOkPayload unique (encodeInitOut FUSE_KERNEL_MINOR_VERSION (uint32 maxIoBytes) (uint32 maxIoBytes))
        else
            let negMinor = if clientMinor < FUSE_KERNEL_MINOR_VERSION then clientMinor else FUSE_KERNEL_MINOR_VERSION
            let maxRa = if clientMaxReadAhead < uint32 maxIoBytes then clientMaxReadAhead else uint32 maxIoBytes
            let maxWr = uint32 maxIoBytes
            mount.Initialized <- true
            mount.NegotiatedMinor <- negMinor
            mount.MaxWrite <- maxWr
            encodeOkPayload unique (encodeInitOut negMinor maxRa maxWr)

let private handleForget (mount: Mount) (req: byte[]) (reqLen: int) (nodeId: uint64) : unit =
    if nodeId <> FUSE_ROOT_ID && reqLen >= FUSE_IN_HEADER_SIZE + FUSE_FORGET_IN_SIZE then
        let nlookup = readU64LE req FUSE_IN_HEADER_SIZE
        let idx = findNodeSlotById mount nodeId
        if idx >= 0 then
            let slot = mount.Nodes.[idx]
            if nlookup >= slot.Lookups then
                slot.InUse <- false
                slot.Path <- ""
                slot.Lookups <- 0UL
            else
                slot.Lookups <- slot.Lookups - nlookup

let private handleLookup (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        let dirIdx = findNodeSlotById mount hdr.NodeId
        if dirIdx < 0 then
            encodeError hdr.Unique ENOENT
        elif not mount.Nodes.[dirIdx].IsDir then
            encodeError hdr.Unique ENOTDIR
        else
            match parseNulString req FUSE_IN_HEADER_SIZE reqLen with
            | Error e -> encodeError hdr.Unique e
            | Ok (struct (name, _)) ->
                match joinChildPath mount.Nodes.[dirIdx].Path name with
                | Error e -> encodeError hdr.Unique e
                | Ok childPath ->
                    match backendStat mount childPath with
                    | Error e -> encodeError hdr.Unique e
                    | Ok (struct (isDir, size)) ->
                        match getOrAllocNode mount childPath isDir with
                        | Error e -> encodeError hdr.Unique e
                        | Ok slotIdx ->
                            encodeOkPayload hdr.Unique (encodeEntryOut mount.Nodes.[slotIdx] size (isReadOnly mount))

let private handleGetAttr (mount: Mount) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        let idx = findNodeSlotById mount hdr.NodeId
        if idx < 0 then
            encodeError hdr.Unique ENOENT
        else
            let slot = mount.Nodes.[idx]
            match backendStat mount slot.Path with
            | Error e -> encodeError hdr.Unique e
            | Ok (struct (isDir, size)) ->
                slot.IsDir <- isDir
                encodeOkPayload hdr.Unique (encodeAttrOut slot.NodeId isDir size (isReadOnly mount))

let private handleMkdir (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        match mount.Backend with
        | ClosureBackend _ -> encodeError hdr.Unique EROFS
        | ScopeBackend grant ->
            if VfsScope.grantRights grant = VfsScope.ReadOnly then
                encodeError hdr.Unique EROFS
            elif reqLen < FUSE_IN_HEADER_SIZE + FUSE_MKDIR_IN_SIZE then
                encodeError hdr.Unique EINVAL
            else
                let dirIdx = findNodeSlotById mount hdr.NodeId
                if dirIdx < 0 then
                    encodeError hdr.Unique ENOENT
                elif not mount.Nodes.[dirIdx].IsDir then
                    encodeError hdr.Unique ENOTDIR
                else
                    match parseNulString req (FUSE_IN_HEADER_SIZE + FUSE_MKDIR_IN_SIZE) reqLen with
                    | Error e -> encodeError hdr.Unique e
                    | Ok (struct (name, _)) ->
                        match joinChildPath mount.Nodes.[dirIdx].Path name with
                        | Error e -> encodeError hdr.Unique e
                        | Ok childPath ->
                            match VfsScope.mkdir grant childPath with
                            | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)
                            | VfsScope.Ok () ->
                                match getOrAllocNode mount childPath true with
                                | Error e -> encodeError hdr.Unique e
                                | Ok slotIdx ->
                                    encodeOkPayload hdr.Unique (encodeEntryOut mount.Nodes.[slotIdx] 0L false)

let private handleUnlink (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        match mount.Backend with
        | ClosureBackend _ -> encodeError hdr.Unique EROFS
        | ScopeBackend grant ->
            if VfsScope.grantRights grant = VfsScope.ReadOnly then
                encodeError hdr.Unique EROFS
            else
                let dirIdx = findNodeSlotById mount hdr.NodeId
                if dirIdx < 0 then
                    encodeError hdr.Unique ENOENT
                elif not mount.Nodes.[dirIdx].IsDir then
                    encodeError hdr.Unique ENOTDIR
                else
                    match parseNulString req FUSE_IN_HEADER_SIZE reqLen with
                    | Error e -> encodeError hdr.Unique e
                    | Ok (struct (name, _)) ->
                        match joinChildPath mount.Nodes.[dirIdx].Path name with
                        | Error e -> encodeError hdr.Unique e
                        | Ok childPath ->
                            match VfsScope.stat grant childPath with
                            | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)
                            | VfsScope.Ok s when s.Kind = VfsScope.Dir -> encodeError hdr.Unique EISDIR
                            | VfsScope.Ok _ ->
                                match VfsScope.delete grant childPath with
                                | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)
                                | VfsScope.Ok () ->
                                    removeNodeByPath mount childPath
                                    encodeOkEmpty hdr.Unique

let private handleRmdir (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        match mount.Backend with
        | ClosureBackend _ -> encodeError hdr.Unique EROFS
        | ScopeBackend grant ->
            if VfsScope.grantRights grant = VfsScope.ReadOnly then
                encodeError hdr.Unique EROFS
            else
                let dirIdx = findNodeSlotById mount hdr.NodeId
                if dirIdx < 0 then
                    encodeError hdr.Unique ENOENT
                elif not mount.Nodes.[dirIdx].IsDir then
                    encodeError hdr.Unique ENOTDIR
                else
                    match parseNulString req FUSE_IN_HEADER_SIZE reqLen with
                    | Error e -> encodeError hdr.Unique e
                    | Ok (struct (name, _)) ->
                        match joinChildPath mount.Nodes.[dirIdx].Path name with
                        | Error e -> encodeError hdr.Unique e
                        | Ok childPath ->
                            match VfsScope.stat grant childPath with
                            | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)
                            | VfsScope.Ok s when s.Kind = VfsScope.File -> encodeError hdr.Unique ENOTDIR
                            | VfsScope.Ok _ ->
                                match VfsScope.delete grant childPath with
                                | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)
                                | VfsScope.Ok () ->
                                    removeNodeByPath mount childPath
                                    encodeOkEmpty hdr.Unique

let private handleRename (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        match mount.Backend with
        | ClosureBackend _ -> encodeError hdr.Unique EROFS
        | ScopeBackend grant ->
            if VfsScope.grantRights grant = VfsScope.ReadOnly then
                encodeError hdr.Unique EROFS
            elif reqLen < FUSE_IN_HEADER_SIZE + FUSE_RENAME_IN_SIZE then
                encodeError hdr.Unique EINVAL
            else
                let newDirId = readU64LE req FUSE_IN_HEADER_SIZE
                let oldDirIdx = findNodeSlotById mount hdr.NodeId
                let newDirIdx = findNodeSlotById mount newDirId
                if oldDirIdx < 0 || newDirIdx < 0 then
                    encodeError hdr.Unique ENOENT
                elif not mount.Nodes.[oldDirIdx].IsDir || not mount.Nodes.[newDirIdx].IsDir then
                    encodeError hdr.Unique ENOTDIR
                else
                    let namesStart = FUSE_IN_HEADER_SIZE + FUSE_RENAME_IN_SIZE
                    match parseNulString req namesStart reqLen with
                    | Error e -> encodeError hdr.Unique e
                    | Ok (struct (oldName, nextPos)) ->
                        match parseNulString req nextPos reqLen with
                        | Error e -> encodeError hdr.Unique e
                        | Ok (struct (newName, _)) ->
                            match joinChildPath mount.Nodes.[oldDirIdx].Path oldName with
                            | Error e -> encodeError hdr.Unique e
                            | Ok oldPath ->
                                match joinChildPath mount.Nodes.[newDirIdx].Path newName with
                                | Error e -> encodeError hdr.Unique e
                                | Ok newPath ->
                                    match VfsScope.rename grant oldPath newPath with
                                    | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)
                                    | VfsScope.Ok () ->
                                        let nodeIdx = findNodeSlotByPath mount oldPath
                                        if nodeIdx >= 0 then
                                            mount.Nodes.[nodeIdx].Path <- newPath
                                        encodeOkEmpty hdr.Unique

let private handleOpen (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        if reqLen < FUSE_IN_HEADER_SIZE + FUSE_OPEN_IN_SIZE then
            encodeError hdr.Unique EINVAL
        else
            let flags = readU32LE req FUSE_IN_HEADER_SIZE
            let idx = findNodeSlotById mount hdr.NodeId
            if idx < 0 then
                encodeError hdr.Unique ENOENT
            elif mount.Nodes.[idx].IsDir then
                encodeError hdr.Unique EISDIR
            elif isReadOnly mount && isWriteOpenFlags flags then
                encodeError hdr.Unique EROFS
            else
                match backendStat mount mount.Nodes.[idx].Path with
                | Error e -> encodeError hdr.Unique e
                | Ok (struct (true, _)) ->
                    mount.Nodes.[idx].IsDir <- true
                    encodeError hdr.Unique EISDIR
                | Ok (struct (false, _)) ->
                    let writable = (not (isReadOnly mount)) && isWritableOpenMode flags
                    match allocHandle mount hdr.NodeId false flags writable with
                    | Error e -> encodeError hdr.Unique e
                    | Ok fh -> encodeOkPayload hdr.Unique (encodeOpenOut fh)

let private handleCreate (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        match mount.Backend with
        | ClosureBackend _ -> encodeError hdr.Unique EROFS
        | ScopeBackend grant ->
            if VfsScope.grantRights grant = VfsScope.ReadOnly then
                encodeError hdr.Unique EROFS
            elif reqLen < FUSE_IN_HEADER_SIZE + FUSE_CREATE_IN_SIZE then
                encodeError hdr.Unique EINVAL
            else
                let flags = readU32LE req FUSE_IN_HEADER_SIZE
                let dirIdx = findNodeSlotById mount hdr.NodeId
                if dirIdx < 0 then
                    encodeError hdr.Unique ENOENT
                elif not mount.Nodes.[dirIdx].IsDir then
                    encodeError hdr.Unique ENOTDIR
                else
                    match parseNulString req (FUSE_IN_HEADER_SIZE + FUSE_CREATE_IN_SIZE) reqLen with
                    | Error e -> encodeError hdr.Unique e
                    | Ok (struct (name, _)) ->
                        match joinChildPath mount.Nodes.[dirIdx].Path name with
                        | Error e -> encodeError hdr.Unique e
                        | Ok childPath ->
                            match VfsScope.stat grant childPath with
                            | VfsScope.Ok _ -> encodeError hdr.Unique EEXIST
                            | VfsScope.Err VfsScope.NotFound ->
                                match VfsScope.write grant childPath [||] with
                                | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)
                                | VfsScope.Ok () ->
                                    match getOrAllocNode mount childPath false with
                                    | Error e -> encodeError hdr.Unique e
                                    | Ok slotIdx ->
                                        let slot = mount.Nodes.[slotIdx]
                                        let writable = isWritableOpenMode flags
                                        match allocHandle mount slot.NodeId false flags writable with
                                        | Error e -> encodeError hdr.Unique e
                                        | Ok fh ->
                                            encodeOkPayload hdr.Unique (encodeCreateOut slot 0L false fh)
                            | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)

let private handleRead (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        if reqLen < FUSE_IN_HEADER_SIZE + FUSE_READ_IN_SIZE then
            encodeError hdr.Unique EINVAL
        else
            let fh = readU64LE req FUSE_IN_HEADER_SIZE
            let offset = readU64LE req (FUSE_IN_HEADER_SIZE + 8)
            let size = readU32LE req (FUSE_IN_HEADER_SIZE + 16)
            if uint64 size > uint64 maxIoBytes || hasOverflowU64Add offset (uint64 size) then
                encodeError hdr.Unique EINVAL
            else
                let hIdx = findHandleSlot mount fh
                if hIdx < 0 || mount.Handles.[hIdx].IsDir then
                    encodeError hdr.Unique EBADF
                else
                    let nIdx = findNodeSlotById mount mount.Handles.[hIdx].NodeId
                    if nIdx < 0 then
                        encodeError hdr.Unique ESTALE
                    else
                        match backendReadFile mount mount.Nodes.[nIdx].Path with
                        | Error e -> encodeError hdr.Unique e
                        | Ok data ->
                            let dataLen = uint64 data.Length
                            if offset >= dataLen || size = 0u then
                                encodeOkEmpty hdr.Unique
                            else
                                let avail = dataLen - offset
                                let take = if uint64 size < avail then int size else int avail
                                let offInt = int offset
                                let out = Array.zeroCreate<byte> take
                                for i = 0 to take - 1 do
                                    out.[i] <- data.[offInt + i]
                                encodeOkPayload hdr.Unique out

let private handleWrite (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        match mount.Backend with
        | ClosureBackend _ -> encodeError hdr.Unique EROFS
        | ScopeBackend grant ->
            if VfsScope.grantRights grant = VfsScope.ReadOnly then
                encodeError hdr.Unique EROFS
            elif reqLen < FUSE_IN_HEADER_SIZE + FUSE_WRITE_IN_SIZE then
                encodeError hdr.Unique EINVAL
            else
                let fh = readU64LE req FUSE_IN_HEADER_SIZE
                let offset = readU64LE req (FUSE_IN_HEADER_SIZE + 8)
                let size = readU32LE req (FUSE_IN_HEADER_SIZE + 16)
                let dataOff = FUSE_IN_HEADER_SIZE + FUSE_WRITE_IN_SIZE
                if uint64 size > uint64 maxIoBytes
                   || hasOverflowU64Add offset (uint64 size)
                   || int64 dataOff + int64 size > int64 reqLen then
                    encodeError hdr.Unique EINVAL
                elif offset + uint64 size > uint64 maxFileBytes then
                    encodeError hdr.Unique ENOSPC
                else
                    let hIdx = findHandleSlot mount fh
                    if hIdx < 0 || mount.Handles.[hIdx].IsDir || not mount.Handles.[hIdx].Writable then
                        encodeError hdr.Unique EBADF
                    else
                        let nIdx = findNodeSlotById mount mount.Handles.[hIdx].NodeId
                        if nIdx < 0 then
                            encodeError hdr.Unique ESTALE
                        else
                            let path = mount.Nodes.[nIdx].Path
                            let existingRes =
                                match VfsScope.read grant path with
                                | VfsScope.Ok bytes -> Ok bytes
                                | VfsScope.Err VfsScope.NotFound -> Ok [||]
                                | VfsScope.Err e -> Error (mapScopeError grant e)
                            match existingRes with
                            | Error e -> encodeError hdr.Unique e
                            | Ok oldData ->
                                let offInt = int offset
                                let szInt = int size
                                let endPos = offInt + szInt
                                let newLen = if endPos > oldData.Length then endPos else oldData.Length
                                let next = Array.zeroCreate<byte> newLen
                                for i = 0 to oldData.Length - 1 do
                                    next.[i] <- oldData.[i]
                                for i = 0 to szInt - 1 do
                                    next.[offInt + i] <- req.[dataOff + i]
                                match VfsScope.write grant path next with
                                | VfsScope.Err e -> encodeError hdr.Unique (mapScopeError grant e)
                                | VfsScope.Ok () -> encodeOkPayload hdr.Unique (encodeWriteOut size)

let private handleOpenDir (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        if reqLen < FUSE_IN_HEADER_SIZE + FUSE_OPEN_IN_SIZE then
            encodeError hdr.Unique EINVAL
        else
            let flags = readU32LE req FUSE_IN_HEADER_SIZE
            let idx = findNodeSlotById mount hdr.NodeId
            if idx < 0 then
                encodeError hdr.Unique ENOENT
            elif not mount.Nodes.[idx].IsDir then
                encodeError hdr.Unique ENOTDIR
            else
                match backendStat mount mount.Nodes.[idx].Path with
                | Error e -> encodeError hdr.Unique e
                | Ok (struct (false, _)) ->
                    mount.Nodes.[idx].IsDir <- false
                    encodeError hdr.Unique ENOTDIR
                | Ok (struct (true, _)) ->
                    match allocHandle mount hdr.NodeId true flags false with
                    | Error e -> encodeError hdr.Unique e
                    | Ok fh -> encodeOkPayload hdr.Unique (encodeOpenOut fh)

let private handleReadDir (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        if reqLen < FUSE_IN_HEADER_SIZE + FUSE_READ_IN_SIZE then
            encodeError hdr.Unique EINVAL
        else
            let fh = readU64LE req FUSE_IN_HEADER_SIZE
            let offset = readU64LE req (FUSE_IN_HEADER_SIZE + 8)
            let size = readU32LE req (FUSE_IN_HEADER_SIZE + 16)
            if uint64 size > uint64 maxIoBytes then
                encodeError hdr.Unique EINVAL
            else
                let hIdx = findHandleSlot mount fh
                if hIdx < 0 || not mount.Handles.[hIdx].IsDir then
                    encodeError hdr.Unique EBADF
                else
                    let nIdx = findNodeSlotById mount mount.Handles.[hIdx].NodeId
                    if nIdx < 0 then
                        encodeError hdr.Unique ESTALE
                    else
                        let dirNode = mount.Nodes.[nIdx]
                        match backendList mount dirNode.Path with
                        | Error e -> encodeError hdr.Unique e
                        | Ok entries ->
                            let parentIno =
                                if dirNode.NodeId = FUSE_ROOT_ID then FUSE_ROOT_ID
                                else
                                    let pIdx = findNodeSlotByPath mount (parentOfPath dirNode.Path)
                                    if pIdx >= 0 then mount.Nodes.[pIdx].NodeId else FUSE_ROOT_ID
                            let cap = int size
                            let tmp = Array.zeroCreate<byte> cap
                            let mutable pos = 0
                            let emit (cookie: uint64) (ino: uint64) (dtype: uint32) (name: string) : bool =
                                if cookie <= offset then
                                    true
                                else
                                    let recLen = align8 (FUSE_DIRENT_HEADER_SIZE + name.Length)
                                    if pos + recLen > cap then
                                        false
                                    else
                                        writeU64LE tmp pos ino
                                        writeU64LE tmp (pos + 8) cookie
                                        writeU32LE tmp (pos + 16) (uint32 name.Length)
                                        writeU32LE tmp (pos + 20) dtype
                                        copyAsciiName name tmp (pos + FUSE_DIRENT_HEADER_SIZE)
                                        pos <- pos + recLen
                                        true
                            let mutable keepGoing = emit 1UL dirNode.NodeId DT_DIR "."
                            if keepGoing then
                                keepGoing <- emit 2UL parentIno DT_DIR ".."
                            let mutable ei = 0
                            while keepGoing && ei < entries.Length do
                                let e = entries.[ei]
                                let cookie = uint64 (ei + 3)
                                let isDir = match e.Kind with VfsScope.Dir -> true | VfsScope.File -> false
                                let childPath = if dirNode.Path.Length = 0 then e.Name else dirNode.Path + "/" + e.Name
                                let existingNode = findNodeSlotByPath mount childPath
                                let ino = if existingNode >= 0 then mount.Nodes.[existingNode].NodeId else (cookie + 0x10000UL)
                                let dtype = if isDir then DT_DIR else DT_REG
                                keepGoing <- emit cookie ino dtype e.Name
                                ei <- ei + 1
                            if pos = 0 then
                                encodeOkEmpty hdr.Unique
                            else
                                encodeOkPayload hdr.Unique (Array.sub tmp 0 pos)

let private handleRelease (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) (expectDir: bool) : byte[] =
    if reqLen < FUSE_IN_HEADER_SIZE + FUSE_RELEASE_IN_SIZE then
        encodeError hdr.Unique EINVAL
    else
        let fh = readU64LE req FUSE_IN_HEADER_SIZE
        let hIdx = findHandleSlot mount fh
        if hIdx < 0 || mount.Handles.[hIdx].IsDir <> expectDir then
            encodeError hdr.Unique EBADF
        else
            freeHandle mount.Handles.[hIdx]
            encodeOkEmpty hdr.Unique

let private handleFlush (mount: Mount) (req: byte[]) (reqLen: int) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () ->
        if reqLen < FUSE_IN_HEADER_SIZE + FUSE_FLUSH_IN_SIZE then
            encodeError hdr.Unique EINVAL
        else
            let fh = readU64LE req FUSE_IN_HEADER_SIZE
            let hIdx = findHandleSlot mount fh
            if hIdx < 0 || mount.Handles.[hIdx].IsDir then
                encodeError hdr.Unique EBADF
            else
                encodeOkEmpty hdr.Unique

let private handleStatfs (mount: Mount) (hdr: FuseInHeader) : byte[] =
    match checkLive mount with
    | Error e -> encodeError hdr.Unique e
    | Ok () -> encodeOkPayload hdr.Unique (encodeStatfsOut mount)

// ============================================================================
// Top-level request dispatcher
// ============================================================================

/// Dispatch one raw FUSE request frame against a Mount.
/// Returns None for FUSE_FORGET (no reply per FUSE specification) and Some reply otherwise.
let dispatch (mount: Mount) (req: byte[]) : byte[] option =
    if req.Length < FUSE_IN_HEADER_SIZE then
        Some (encodeError 0UL EINVAL)
    else
        match tryDecodeInHeader req with
        | None -> Some (encodeError 0UL EINVAL)
        | Some hdr ->
            if hdr.Opcode = FUSE_FORGET then
                if int64 hdr.Len >= int64 FUSE_IN_HEADER_SIZE
                   && int64 hdr.Len <= int64 req.Length
                   && int64 hdr.Len <= int64 maxRequestBytes then
                    handleForget mount req (int hdr.Len) hdr.NodeId
                None
            elif int64 hdr.Len < int64 FUSE_IN_HEADER_SIZE
                 || int64 hdr.Len > int64 req.Length
                 || int64 hdr.Len > int64 maxRequestBytes then
                Some (encodeError hdr.Unique EINVAL)
            else
                let reqLen = int hdr.Len
                let reply =
                    match hdr.Opcode with
                    | FUSE_INIT -> handleInit mount req reqLen hdr.Unique
                    | FUSE_LOOKUP -> handleLookup mount req reqLen hdr
                    | FUSE_GETATTR -> handleGetAttr mount hdr
                    | FUSE_MKDIR -> handleMkdir mount req reqLen hdr
                    | FUSE_UNLINK -> handleUnlink mount req reqLen hdr
                    | FUSE_RMDIR -> handleRmdir mount req reqLen hdr
                    | FUSE_RENAME -> handleRename mount req reqLen hdr
                    | FUSE_OPEN -> handleOpen mount req reqLen hdr
                    | FUSE_CREATE -> handleCreate mount req reqLen hdr
                    | FUSE_READ -> handleRead mount req reqLen hdr
                    | FUSE_WRITE -> handleWrite mount req reqLen hdr
                    | FUSE_OPENDIR -> handleOpenDir mount req reqLen hdr
                    | FUSE_READDIR -> handleReadDir mount req reqLen hdr
                    | FUSE_RELEASE -> handleRelease mount req reqLen hdr false
                    | FUSE_RELEASEDIR -> handleRelease mount req reqLen hdr true
                    | FUSE_FLUSH -> handleFlush mount req reqLen hdr
                    | FUSE_STATFS -> handleStatfs mount hdr
                    | _ -> encodeError hdr.Unique ENOSYS
                Some reply

// ============================================================================
// Seeded read-only "nixstore" closure defaults (for Linux guest /nix/store)
// ============================================================================

let defaultNixTag = "nixstore"
let defaultNixDemoDir = "rbt-demo"
let defaultNixDemoPath = "rbt-demo/hello.txt"
let defaultNixDemoContent = "Hello from rbt-os Packages/1 nixstore closure!\n"
let defaultNixManifestPath = "rbt-demo/manifest.txt"
let defaultNixManifestContent = "package=rbt-demo\nversion=1.0.0\nmode=ro\ntag=nixstore\n"
let defaultNixCoreutilsReadmePath = "0core0001rbt00000000000000000000-coreutils-9.5/README"
let defaultNixCoreutilsReadmeContent = "rbt-os core-cli closure (read-only virtiofs)\n"

let private asciiBytes (s: string) : byte[] =
    let out = Array.zeroCreate<byte> s.Length
    let mutable i = 0
    while i < s.Length do
        out.[i] <- byte (int s.[i] &&& 0xFF)
        i <- i + 1
    out

let defaultNixStoreEntries () : ClosureEntry[] =
    [| closureEntryBytes defaultNixDemoPath (asciiBytes defaultNixDemoContent)
       closureEntryBytes defaultNixManifestPath (asciiBytes defaultNixManifestContent)
       closureEntryBytes defaultNixCoreutilsReadmePath (asciiBytes defaultNixCoreutilsReadmeContent) |]

let createDefaultNixStoreMount () : Mount =
    createClosureRoMount (defaultNixStoreEntries ())

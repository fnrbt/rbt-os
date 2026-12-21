module NtVfsBridge

// ============================================================================
// Capability-scoped NT storage bridge over VfsScope.
//
// Zero ambient VFS authority: every session is bound to an explicit
// VfsScope.Grant and strictly delegates all directory/file operations and
// authorization, containment, rights, quota, and revocation checks to
// VfsScope.
//
// Also provides a pure-F# NT path normalizer and a 512-byte sector adapter
// over 4 KiB block callbacks (ready to bind directly to a BlockLease grant).
// ============================================================================

[<Literal>]
let maxHandles = 64

[<Literal>]
let maxFileSize = 67108864 // 64 MiB safety cap per file buffer

[<Literal>]
let ntSectorBytes = 512

[<Literal>]
let blockBytes = 4096

[<Literal>]
let sectorsPerBlock = 8

type NtFileError =
    | InvalidNtPath
    | Scope of VfsScope.ScopeError
    | HandleClosed
    | InvalidHandle
    | TooManyHandles
    | OffsetOutOfRange

type NtOpenMode =
    | OpenRead
    | OpenWriteTruncate
    | OpenReadWrite

type NtResult<'T> =
    | NtOk of 'T
    | NtErr of NtFileError

let private isAsciiAlpha (c: int) =
    (c >= 65 && c <= 90) || (c >= 97 && c <= 122)

let private isSeparator (c: int) =
    c = 47 || c = 92 // '/' or '\\'

let private isForbiddenNtChar (c: int) =
    // Reject NUL, control chars, DEL, and NT wildcard / reserved / ADS chars:
    //   ':' (58), '*' (42), '?' (63), '<' (60), '>' (62), '"' (34), '|' (124)
    c < 32 || c >= 127 ||
    c = 58 || c = 42 || c = 63 || c = 60 || c = 62 || c = 34 || c = 124

let private isUncPrefix (s: string) (start: int) =
    let rem = s.Length - start
    if rem < 4 then false
    else
        let c0 = int s.[start]
        let c1 = int s.[start + 1]
        let c2 = int s.[start + 2]
        let c3 = int s.[start + 3]
        (c0 = 85 || c0 = 117) && // 'U' / 'u'
        (c1 = 78 || c1 = 110) && // 'N' / 'n'
        (c2 = 67 || c2 = 99)  && // 'C' / 'c'
        isSeparator c3

/// Strictly normalize a relative NT path into a canonical VfsScope path.
///
/// Rules:
///   - Strips a single optional leading `\??\` prefix (rejects empty `\??\`
///     and `\??\UNC\...` / `\??\\...` / `\??\C:\...` after stripping).
///   - Converts `\` separators to `/`.
///   - Rejects drive letters (`C:\...`, `c:/...`, `C:rel`).
///   - Rejects UNC paths (`\\server\share`, `//server/share`).
///   - Rejects leading `/` or `\` (absolute/root escape).
///   - Rejects alternate data streams (`foo:bar`, any `:`).
///   - Rejects wildcards (`*`, `?`), reserved NT chars (`<`, `>`, `"`, `|`),
///     NUL, control chars, and non-ASCII/DEL bytes.
///   - Rejects consecutive separators (`//`, `\\`, `\/`, `/\`) and trailing
///     separators (`foo/`, `foo\`).
///   - Rejects `..` traversal segments and segments ending in space or `.`
///     (other than the standalone `.` normalization segment).
///   - Enforces VfsScope.maxSegmentLen (56) and VfsScope.maxPathDepth (32).
///   - Normalizes standalone `.` segments strictly inside the granted subtree.
let normalizeNtPath (raw: string) : VfsScope.ScopeResult<string> =
    let rawLen = raw.Length
    if rawLen = 0 then
        VfsScope.Ok ""
    else
        let hadPrefix =
            rawLen >= 4 &&
            int raw.[0] = 92 && // '\\'
            int raw.[1] = 63 && // '?'
            int raw.[2] = 63 && // '?'
            int raw.[3] = 92    // '\\'
        let startIdx = if hadPrefix then 4 else 0
        if startIdx >= rawLen then
            // Reject bare `\??\`.
            VfsScope.Err VfsScope.InvalidPath
        elif hadPrefix && isUncPrefix raw startIdx then
            // Reject `\??\UNC\...`.
            VfsScope.Err VfsScope.InvalidPath
        elif isSeparator (int raw.[startIdx]) then
            // Reject leading `/`, `\`, UNC `\\...`, `//...`, and `\??\\...`.
            VfsScope.Err VfsScope.InvalidPath
        elif (rawLen - startIdx) >= 2 && isAsciiAlpha (int raw.[startIdx]) && int raw.[startIdx + 1] = 58 then
            // Reject drive letters (`C:...`, `c:/...`, `\??\C:\...`).
            VfsScope.Err VfsScope.InvalidPath
        elif isSeparator (int raw.[rawLen - 1]) then
            // Reject trailing separator.
            VfsScope.Err VfsScope.InvalidPath
        else
            let segs = Array.zeroCreate<string> VfsScope.maxPathDepth
            let mutable count = 0
            let mutable pos = startIdx
            let mutable ok = true
            while ok && pos < rawLen do
                let segStart = pos
                while ok && pos < rawLen && not (isSeparator (int raw.[pos])) do
                    let c = int raw.[pos]
                    if isForbiddenNtChar c then
                        ok <- false
                    pos <- pos + 1
                if ok then
                    let segLen = pos - segStart
                    if segLen <= 0 || segLen > VfsScope.maxSegmentLen then
                        ok <- false
                    else
                        let seg = raw.Substring(segStart, segLen)
                        if seg = ".." then
                            ok <- false
                        elif seg = "." then
                            ()
                        else
                            let lastChar = int seg.[segLen - 1]
                            // Reject trailing space or dot on NT segment names.
                            if lastChar = 32 || lastChar = 46 then
                                ok <- false
                            elif count >= VfsScope.maxPathDepth then
                                ok <- false
                            else
                                segs.[count] <- seg
                                count <- count + 1
                    if ok && pos < rawLen then
                        // Skip single separator; next char must not be a separator.
                        pos <- pos + 1
                        if pos >= rawLen || isSeparator (int raw.[pos]) then
                            ok <- false
            if not ok then
                VfsScope.Err VfsScope.InvalidPath
            elif count = 0 then
                VfsScope.Ok ""
            else
                let mutable out = segs.[0]
                for i = 1 to count - 1 do
                    out <- out + "/" + segs.[i]
                VfsScope.Ok out

let private normalizeFilePath (raw: string) : NtResult<string> =
    match normalizeNtPath raw with
    | VfsScope.Err _ -> NtErr InvalidNtPath
    | VfsScope.Ok "" -> NtErr InvalidNtPath
    | VfsScope.Ok p -> NtOk p

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    for i = 0 to len - 1 do
        dst.[dstOff + i] <- src.[srcOff + i]

type private HandleEntry = {
    mutable Active: bool
    mutable Gen: int
    mutable Path: string
    mutable Mode: NtOpenMode
    mutable Data: byte[]
    mutable Dirty: bool
}

type NtVfsSession = private {
    Grant: VfsScope.Grant
    Handles: HandleEntry[]
    mutable NextGen: int
    mutable Closed: bool
}

[<Literal>]
let private handleSlotMask = 0xFF

[<Literal>]
let private handleSlotShift = 8

[<Literal>]
let private maxHandleGen = 0x7FFFFF

let createSessionWithLimit (grant: VfsScope.Grant) (limit: int) : NtResult<NtVfsSession> =
    if not (VfsScope.isLive grant) then
        NtErr (Scope VfsScope.Revoked)
    else
        let cap =
            if limit < 1 then 1
            elif limit > maxHandles then maxHandles
            else limit
        let handles = Array.zeroCreate<HandleEntry> cap
        for i = 0 to cap - 1 do
            handles.[i] <- {
                Active = false
                Gen = 0
                Path = ""
                Mode = OpenRead
                Data = [||]
                Dirty = false
            }
        NtOk { Grant = grant; Handles = handles; NextGen = 1; Closed = false }

let createSession (grant: VfsScope.Grant) : NtResult<NtVfsSession> =
    createSessionWithLimit grant maxHandles

let private checkSessionLive (session: NtVfsSession) : NtResult<unit> =
    if not (VfsScope.isLive session.Grant) then NtErr (Scope VfsScope.Revoked)
    elif session.Closed then NtErr (Scope VfsScope.Revoked)
    else NtOk ()

let private nextHandleGen (session: NtVfsSession) : int =
    let g = session.NextGen
    session.NextGen <- if g >= maxHandleGen then 1 else g + 1
    g

let private findFreeSlot (session: NtVfsSession) : int =
    let mutable found = -1
    let mutable i = 0
    while i < session.Handles.Length && found < 0 do
        if not session.Handles.[i].Active then
            found <- i
        i <- i + 1
    found

let private lookupHandle (session: NtVfsSession) (handle: int) : NtResult<HandleEntry> =
    if not (VfsScope.isLive session.Grant) then
        NtErr (Scope VfsScope.Revoked)
    elif handle <= 0 then
        NtErr InvalidHandle
    else
        let slot = (handle &&& handleSlotMask) - 1
        let gen = handle >>> handleSlotShift
        if gen <= 0 || slot < 0 || slot >= session.Handles.Length then
            NtErr InvalidHandle
        elif session.Closed then
            NtErr HandleClosed
        else
            let entry = session.Handles.[slot]
            if entry.Gen = 0 then
                NtErr InvalidHandle
            elif entry.Gen <> gen || not entry.Active then
                NtErr HandleClosed
            else
                NtOk entry

let openHandleCount (session: NtVfsSession) : int =
    let mutable n = 0
    for i = 0 to session.Handles.Length - 1 do
        if session.Handles.[i].Active then
            n <- n + 1
    n

let stat (session: NtVfsSession) (rawPath: string) : NtResult<VfsScope.Stat> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeNtPath rawPath with
        | VfsScope.Err _ -> NtErr InvalidNtPath
        | VfsScope.Ok path ->
            match VfsScope.stat session.Grant path with
            | VfsScope.Ok s -> NtOk s
            | VfsScope.Err e -> NtErr (Scope e)

let listDir (session: NtVfsSession) (rawPath: string) : NtResult<VfsScope.DirEntry[]> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeNtPath rawPath with
        | VfsScope.Err _ -> NtErr InvalidNtPath
        | VfsScope.Ok path ->
            match VfsScope.list session.Grant path with
            | VfsScope.Ok entries -> NtOk entries
            | VfsScope.Err e -> NtErr (Scope e)

let mkdir (session: NtVfsSession) (rawPath: string) : NtResult<unit> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeFilePath rawPath with
        | NtErr e -> NtErr e
        | NtOk path ->
            match VfsScope.mkdir session.Grant path with
            | VfsScope.Ok () -> NtOk ()
            | VfsScope.Err e -> NtErr (Scope e)

let deletePath (session: NtVfsSession) (rawPath: string) : NtResult<unit> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeFilePath rawPath with
        | NtErr e -> NtErr e
        | NtOk path ->
            match VfsScope.delete session.Grant path with
            | VfsScope.Ok () -> NtOk ()
            | VfsScope.Err e -> NtErr (Scope e)

let readFile (session: NtVfsSession) (rawPath: string) : NtResult<byte[]> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeFilePath rawPath with
        | NtErr e -> NtErr e
        | NtOk path ->
            match VfsScope.read session.Grant path with
            | VfsScope.Ok data -> NtOk data
            | VfsScope.Err e -> NtErr (Scope e)

let writeFile (session: NtVfsSession) (rawPath: string) (data: byte[]) : NtResult<unit> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        if data.Length > maxFileSize then
            NtErr OffsetOutOfRange
        else
            match normalizeFilePath rawPath with
            | NtErr e -> NtErr e
            | NtOk path ->
                match VfsScope.write session.Grant path data with
                | VfsScope.Ok () -> NtOk ()
                | VfsScope.Err e -> NtErr (Scope e)

let openFile (session: NtVfsSession) (rawPath: string) (mode: NtOpenMode) : NtResult<int> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeFilePath rawPath with
        | NtErr e -> NtErr e
        | NtOk path ->
            let slot = findFreeSlot session
            if slot < 0 then
                NtErr TooManyHandles
            else
                let loaded =
                    match mode with
                    | OpenRead ->
                        match VfsScope.read session.Grant path with
                        | VfsScope.Ok data -> NtOk data
                        | VfsScope.Err e -> NtErr (Scope e)
                    | OpenWriteTruncate ->
                        match VfsScope.write session.Grant path [||] with
                        | VfsScope.Ok () -> NtOk [||]
                        | VfsScope.Err e -> NtErr (Scope e)
                    | OpenReadWrite ->
                        if VfsScope.grantRights session.Grant <> VfsScope.ReadWrite then
                            NtErr (Scope VfsScope.Denied)
                        else
                            match VfsScope.read session.Grant path with
                            | VfsScope.Ok data -> NtOk data
                            | VfsScope.Err VfsScope.NotFound ->
                                match VfsScope.write session.Grant path [||] with
                                | VfsScope.Ok () -> NtOk [||]
                                | VfsScope.Err e -> NtErr (Scope e)
                            | VfsScope.Err e -> NtErr (Scope e)
                match loaded with
                | NtErr e -> NtErr e
                | NtOk data ->
                    let gen = nextHandleGen session
                    let entry = session.Handles.[slot]
                    entry.Active <- true
                    entry.Gen <- gen
                    entry.Path <- path
                    entry.Mode <- mode
                    entry.Data <- data
                    entry.Dirty <- false
                    NtOk ((gen <<< handleSlotShift) ||| (slot + 1))

let readAt (session: NtVfsSession) (handle: int) (offset: int64) (len: int) : NtResult<byte[]> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        if entry.Mode = OpenWriteTruncate then
            NtErr (Scope VfsScope.Denied)
        elif offset < 0L || len < 0 || offset > int64 entry.Data.Length then
            NtErr OffsetOutOfRange
        else
            let off = int offset
            let avail = min len (entry.Data.Length - off)
            if avail = 0 then
                NtOk [||]
            else
                let out = Array.zeroCreate<byte> avail
                copyBytes entry.Data off out 0 avail
                NtOk out

let writeAt (session: NtVfsSession) (handle: int) (offset: int64) (data: byte[]) : NtResult<int> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        if entry.Mode = OpenRead then
            NtErr (Scope VfsScope.Denied)
        elif offset < 0L || offset > int64 maxFileSize || int64 data.Length > int64 maxFileSize - offset then
            NtErr OffsetOutOfRange
        else
            let off = int offset
            let endPos = off + data.Length
            let oldLen = entry.Data.Length
            let newLen = if endPos > oldLen then endPos else oldLen
            let next = Array.zeroCreate<byte> newLen
            if oldLen > 0 then
                copyBytes entry.Data 0 next 0 oldLen
            if data.Length > 0 then
                copyBytes data 0 next off data.Length
            match VfsScope.write session.Grant entry.Path next with
            | VfsScope.Err e -> NtErr (Scope e)
            | VfsScope.Ok () ->
                entry.Data <- next
                entry.Dirty <- false
                NtOk data.Length

let truncate (session: NtVfsSession) (handle: int) (newSize: int64) : NtResult<unit> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        if entry.Mode = OpenRead then
            NtErr (Scope VfsScope.Denied)
        elif newSize < 0L || newSize > int64 maxFileSize then
            NtErr OffsetOutOfRange
        else
            let targetLen = int newSize
            let next = Array.zeroCreate<byte> targetLen
            let keep = min targetLen entry.Data.Length
            if keep > 0 then
                copyBytes entry.Data 0 next 0 keep
            match VfsScope.write session.Grant entry.Path next with
            | VfsScope.Err e -> NtErr (Scope e)
            | VfsScope.Ok () ->
                entry.Data <- next
                entry.Dirty <- false
                NtOk ()

let flush (session: NtVfsSession) (handle: int) : NtResult<unit> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        if entry.Dirty && entry.Mode <> OpenRead then
            match VfsScope.write session.Grant entry.Path entry.Data with
            | VfsScope.Err e -> NtErr (Scope e)
            | VfsScope.Ok () ->
                entry.Dirty <- false
                NtOk ()
        else
            NtOk ()

let closeFile (session: NtVfsSession) (handle: int) : NtResult<unit> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        entry.Active <- false
        entry.Path <- ""
        entry.Data <- [||]
        entry.Dirty <- false
        NtOk ()

let closeSession (session: NtVfsSession) : unit =
    if not session.Closed then
        session.Closed <- true
        for i = 0 to session.Handles.Length - 1 do
            let e = session.Handles.[i]
            e.Active <- false
            e.Path <- ""
            e.Data <- [||]
            e.Dirty <- false

// ============================================================================
// 512-byte NT sector adapter over 4 KiB block callbacks.
// Ready to bind directly to BlockLease.SessionGrant read/write/flush ops.
// ============================================================================

type SectorDisk = {
    SectorCount: int64
    ReadSector: int64 -> byte[] -> int -> bool
    WriteSector: int64 -> byte[] -> int -> bool
    Flush: unit -> bool
}

let diskFromBlockOps
    (blockCount: int64)
    (read4k: int64 -> byte[] -> int -> bool)
    (write4k: int64 -> byte[] -> int -> bool)
    (flush: unit -> bool)
    : SectorDisk =
    let maxBlocks = 0x7FFFFFFFFFFFFFFFL / int64 sectorsPerBlock
    let sectorCount =
        if blockCount <= 0L || blockCount > maxBlocks then 0L
        else blockCount * int64 sectorsPerBlock
    let scratch = Array.zeroCreate<byte> blockBytes
    let readSector (lba: int64) (dst: byte[]) (dstOff: int) : bool =
        if lba < 0L || lba >= sectorCount || dstOff < 0 || dstOff > dst.Length - ntSectorBytes then
            false
        else
            let blockIdx = lba / int64 sectorsPerBlock
            let inBlockOff = int (lba % int64 sectorsPerBlock) * ntSectorBytes
            if not (read4k blockIdx scratch 0) then
                false
            else
                copyBytes scratch inBlockOff dst dstOff ntSectorBytes
                true
    let writeSector (lba: int64) (src: byte[]) (srcOff: int) : bool =
        if lba < 0L || lba >= sectorCount || srcOff < 0 || srcOff > src.Length - ntSectorBytes then
            false
        else
            let blockIdx = lba / int64 sectorsPerBlock
            let inBlockOff = int (lba % int64 sectorsPerBlock) * ntSectorBytes
            if not (read4k blockIdx scratch 0) then
                false
            else
                copyBytes src srcOff scratch inBlockOff ntSectorBytes
                write4k blockIdx scratch 0
    let flushDisk () : bool =
        if sectorCount <= 0L then false
        else flush ()
    { SectorCount = sectorCount
      ReadSector = readSector
      WriteSector = writeSector
      Flush = flushDisk }

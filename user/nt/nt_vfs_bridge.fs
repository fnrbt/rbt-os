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
let maxFileSize = 67108864 // 64 MiB safety cap on writable operations (reads are uncapped)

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
///   - Enforces VfsScope.maxSegmentLen and VfsScope.maxPathDepth.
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

/// Flat name of a session-mounted file: exactly `P:\name` or `\??\P:\name`.
/// Every other drive, separator, stream, wildcard or dot form is rejected.
let normalizeMountedName (raw: string) : VfsScope.ScopeResult<string> =
    let start = if raw.Length >= 4 && raw.Substring(0, 4) = @"\??\" then 4 else 0
    if raw.Length - start <= 3 ||
       (int raw.[start] ||| 32) <> 112 || // 'P' / 'p'
       int raw.[start + 1] <> 58 ||
       int raw.[start + 2] <> 92 then
        VfsScope.Err VfsScope.InvalidPath
    else
        let name = raw.Substring(start + 3)
        let mutable flat = true
        for i = 0 to name.Length - 1 do
            if isSeparator (int name.[i]) then flat <- false
        if not flat then VfsScope.Err VfsScope.InvalidPath
        else
            match normalizeNtPath name with
            | VfsScope.Ok p when p = name -> VfsScope.Ok name
            | _ -> VfsScope.Err VfsScope.InvalidPath

let private normalizeFilePath (raw: string) : NtResult<string> =
    match normalizeNtPath raw with
    | VfsScope.Err _ -> NtErr InvalidNtPath
    | VfsScope.Ok "" -> NtErr InvalidNtPath
    | VfsScope.Ok p -> NtOk p

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    if len > 0 then
        Array.blit src srcOff dst dstOff len

// ----------------------------------------------------------------------------
// Case-insensitive (ASCII) path resolution over VfsScope.list.
//
// Every component is matched against a fresh listing of its parent, so the
// path handed to VfsScope always carries the stored spelling. More than one
// match fails closed, even when one of them is an exact match.
// ----------------------------------------------------------------------------

type private ResolvedPath =
    | Existing of string
    | NewLeaf of string

let private foldAscii (c: int) =
    if c >= 65 && c <= 90 then c + 32 else c

let private sameNtName (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < a.Length do
            if foldAscii (int a.[i]) <> foldAscii (int b.[i]) then
                same <- false
            i <- i + 1
        same

/// A listing name must be exactly one valid VfsScope path component.
let private isValidListingName (name: string) : bool =
    if name.Length = 0 || name.Length > VfsScope.maxSegmentLen then false
    elif name = "." || name = ".." then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < name.Length do
            let c = int name.[i]
            if c < 32 || c >= 127 || isSeparator c then
                ok <- false
            i <- i + 1
        ok

let private listChecked (grant: VfsScope.Grant) (path: string) : NtResult<VfsScope.DirEntry[]> =
    match VfsScope.list grant path with
    | VfsScope.Err e -> NtErr (Scope e)
    | VfsScope.Ok entries ->
        let mutable ok = true
        let mutable i = 0
        while ok && i < entries.Length do
            if not (isValidListingName entries.[i].Name) then
                ok <- false
            i <- i + 1
        if ok then NtOk entries
        else NtErr (Scope VfsScope.BackendError)

/// Resolve an already normalized path to its stored spelling. A missing final
/// component yields NewLeaf (requested spelling) only when allowNew is set.
let private resolvePath (grant: VfsScope.Grant) (path: string) (allowNew: bool) : NtResult<ResolvedPath> =
    let mutable resolved = ""
    let mutable pos = 0
    let mutable result = NtOk (Existing "")
    let mutable finished = path.Length = 0
    while not finished do
        let start = pos
        while pos < path.Length && int path.[pos] <> 47 do
            pos <- pos + 1
        let name = path.Substring(start, pos - start)
        let isLast = pos >= path.Length
        match listChecked grant resolved with
        | NtErr e ->
            result <- NtErr e
            finished <- true
        | NtOk entries ->
            let mutable hit = -1
            let mutable hits = 0
            for i = 0 to entries.Length - 1 do
                if sameNtName entries.[i].Name name then
                    hit <- i
                    hits <- hits + 1
            let prefix = if resolved.Length = 0 then "" else resolved + "/"
            if hits > 1 then
                result <- NtErr (Scope VfsScope.InvalidPath)
                finished <- true
            elif hits = 0 then
                result <-
                    if isLast && allowNew then NtOk (NewLeaf (prefix + name))
                    else NtErr (Scope VfsScope.NotFound)
                finished <- true
            elif not isLast && entries.[hit].Kind <> VfsScope.Dir then
                result <- NtErr (Scope VfsScope.NotDirectory)
                finished <- true
            else
                resolved <- prefix + entries.[hit].Name
                if isLast then
                    result <- NtOk (Existing resolved)
                    finished <- true
                else
                    pos <- pos + 1
    result

let private resolveExisting (grant: VfsScope.Grant) (path: string) : NtResult<string> =
    match resolvePath grant path false with
    | NtErr e -> NtErr e
    | NtOk (Existing p) -> NtOk p
    | NtOk (NewLeaf _) -> NtErr (Scope VfsScope.NotFound)

/// Resolve for a mutation. Rights come first so a read-only grant is always
/// denied, whatever the tree looks like.
let private resolveForWrite (grant: VfsScope.Grant) (path: string) (allowNew: bool) : NtResult<ResolvedPath> =
    if not (VfsScope.isLive grant) then NtErr (Scope VfsScope.Revoked)
    elif VfsScope.grantRights grant <> VfsScope.ReadWrite then NtErr (Scope VfsScope.Denied)
    else resolvePath grant path allowNew

/// After creating a leaf, check that no case-variant sibling raced in. Nothing
/// is rolled back on failure: the name may already belong to another writer.
let private confirmCreated (grant: VfsScope.Grant) (path: string) : NtResult<unit> =
    match resolveExisting grant path with
    | NtErr e -> NtErr e
    | NtOk p when p = path -> NtOk ()
    | NtOk _ -> NtErr (Scope VfsScope.InvalidPath)

/// Create or replace a whole file, returning its stored path.
let private replaceFile (grant: VfsScope.Grant) (path: string) (data: byte[]) : NtResult<string> =
    match resolveForWrite grant path true with
    | NtErr e -> NtErr e
    | NtOk (Existing p) ->
        match VfsScope.write grant p data with
        | VfsScope.Ok () -> NtOk p
        | VfsScope.Err e -> NtErr (Scope e)
    | NtOk (NewLeaf p) ->
        match VfsScope.write grant p data with
        | VfsScope.Err e -> NtErr (Scope e)
        | VfsScope.Ok () ->
            match confirmCreated grant p with
            | NtOk () -> NtOk p
            | NtErr e -> NtErr e

let private statFile (grant: VfsScope.Grant) (path: string) : NtResult<int64> =
    match VfsScope.stat grant path with
    | VfsScope.Err e -> NtErr (Scope e)
    | VfsScope.Ok s ->
        if s.Kind = VfsScope.Dir then NtErr (Scope VfsScope.IsDirectory)
        elif s.Size < 0L then NtErr (Scope VfsScope.BackendError)
        else NtOk s.Size

// Handles hold no file contents: every operation goes to the current file.
type private HandleEntry = {
    mutable Active: bool
    mutable Gen: int
    mutable Path: string
    mutable Mode: NtOpenMode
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
            match resolveExisting session.Grant path with
            | NtErr e -> NtErr e
            | NtOk p ->
                match VfsScope.stat session.Grant p with
                | VfsScope.Ok s -> NtOk s
                | VfsScope.Err e -> NtErr (Scope e)

let listDir (session: NtVfsSession) (rawPath: string) : NtResult<VfsScope.DirEntry[]> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeNtPath rawPath with
        | VfsScope.Err _ -> NtErr InvalidNtPath
        | VfsScope.Ok path ->
            match resolveExisting session.Grant path with
            | NtErr e -> NtErr e
            | NtOk p -> listChecked session.Grant p

let mkdir (session: NtVfsSession) (rawPath: string) : NtResult<unit> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeFilePath rawPath with
        | NtErr e -> NtErr e
        | NtOk path ->
            match resolveForWrite session.Grant path true with
            | NtErr e -> NtErr e
            | NtOk (Existing _) -> NtErr (Scope VfsScope.AlreadyExists)
            | NtOk (NewLeaf p) ->
                match VfsScope.mkdir session.Grant p with
                | VfsScope.Ok () -> confirmCreated session.Grant p
                | VfsScope.Err e -> NtErr (Scope e)

let deletePath (session: NtVfsSession) (rawPath: string) : NtResult<unit> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeFilePath rawPath with
        | NtErr e -> NtErr e
        | NtOk path ->
            match resolveForWrite session.Grant path false with
            | NtErr e -> NtErr e
            | NtOk (NewLeaf _) -> NtErr (Scope VfsScope.NotFound)
            | NtOk (Existing p) ->
                match VfsScope.delete session.Grant p with
                | VfsScope.Ok () -> NtOk ()
                | VfsScope.Err e -> NtErr (Scope e)

let readFile (session: NtVfsSession) (rawPath: string) : NtResult<byte[]> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeFilePath rawPath with
        | NtErr e -> NtErr e
        | NtOk path ->
            match resolveExisting session.Grant path with
            | NtErr e -> NtErr e
            | NtOk p ->
                match VfsScope.read session.Grant p with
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
                match replaceFile session.Grant path data with
                | NtOk _ -> NtOk ()
                | NtErr e -> NtErr e

/// Open an existing file for read/write, or create it empty.
let private openOrCreate (grant: VfsScope.Grant) (path: string) : NtResult<string> =
    let existing (p: string) : NtResult<string> =
        match statFile grant p with
        | NtOk _ -> NtOk p
        | NtErr e -> NtErr e
    match resolveForWrite grant path true with
    | NtErr e -> NtErr e
    | NtOk (Existing p) -> existing p
    | NtOk (NewLeaf p) ->
        // Recheck right before creating: never empty a file that raced in.
        match VfsScope.stat grant p with
        | VfsScope.Ok _ ->
            match confirmCreated grant p with
            | NtOk () -> existing p
            | NtErr e -> NtErr e
        | VfsScope.Err VfsScope.NotFound ->
            match VfsScope.write grant p [||] with
            | VfsScope.Err e -> NtErr (Scope e)
            | VfsScope.Ok () ->
                match confirmCreated grant p with
                | NtOk () -> NtOk p
                | NtErr e -> NtErr e
        | VfsScope.Err e -> NtErr (Scope e)

let openFile (session: NtVfsSession) (rawPath: string) (mode: NtOpenMode) : NtResult<int> =
    match checkSessionLive session with
    | NtErr e -> NtErr e
    | NtOk () ->
        match normalizeFilePath rawPath with
        | NtErr e -> NtErr e
        | NtOk path ->
            // Refuse before touching the store when no handle is available.
            if findFreeSlot session < 0 then
                NtErr TooManyHandles
            else
                let opened =
                    match mode with
                    | OpenRead ->
                        match resolveExisting session.Grant path with
                        | NtErr e -> NtErr e
                        | NtOk p ->
                            match statFile session.Grant p with
                            | NtOk _ -> NtOk p
                            | NtErr e -> NtErr e
                    | OpenWriteTruncate -> replaceFile session.Grant path [||]
                    | OpenReadWrite -> openOrCreate session.Grant path
                match opened with
                | NtErr e -> NtErr e
                | NtOk p ->
                    // Store calls may yield, so recheck the session and slot.
                    match checkSessionLive session with
                    | NtErr e -> NtErr e
                    | NtOk () ->
                        let slot = findFreeSlot session
                        if slot < 0 then
                            NtErr TooManyHandles
                        else
                            let gen = nextHandleGen session
                            let entry = session.Handles.[slot]
                            entry.Active <- true
                            entry.Gen <- gen
                            entry.Path <- p
                            entry.Mode <- mode
                            NtOk ((gen <<< handleSlotShift) ||| (slot + 1))

let readAt (session: NtVfsSession) (handle: int) (offset: int64) (len: int) : NtResult<byte[]> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        if entry.Mode = OpenWriteTruncate then
            NtErr (Scope VfsScope.Denied)
        elif offset < 0L || len < 0 then
            NtErr OffsetOutOfRange
        else
            let path = entry.Path
            match statFile session.Grant path with
            | NtErr e -> NtErr e
            | NtOk size ->
                if offset > size then
                    NtErr OffsetOutOfRange
                elif len = 0 || offset = size then
                    NtOk [||]
                else
                    match VfsScope.readRange session.Grant path offset len with
                    | VfsScope.Err e -> NtErr (Scope e)
                    | VfsScope.Ok data ->
                        if data.Length > len then NtErr (Scope VfsScope.BackendError)
                        else NtOk data

let writeAt (session: NtVfsSession) (handle: int) (offset: int64) (data: byte[]) : NtResult<int> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        if entry.Mode = OpenRead then
            NtErr (Scope VfsScope.Denied)
        elif offset < 0L || offset > int64 maxFileSize || int64 data.Length > int64 maxFileSize - offset then
            NtErr OffsetOutOfRange
        else
            let path = entry.Path
            match statFile session.Grant path with
            | NtErr e -> NtErr e
            | NtOk size ->
                // VfsScope.writeRange needs a native range-write hook and never
                // rewrites the whole file. Without the hook, report files over
                // the cap as out of range here; smaller ones get its error.
                if size > int64 maxFileSize && not (VfsScope.supportsRangeWrites session.Grant) then
                    NtErr OffsetOutOfRange
                else
                    match VfsScope.writeRange session.Grant path offset data with
                    | VfsScope.Err e -> NtErr (Scope e)
                    | VfsScope.Ok written ->
                        if written < 0 || written > data.Length then NtErr (Scope VfsScope.BackendError)
                        else NtOk written

/// Zero-copy slice view into a shared memory / pipe buffer.
[<Struct>]
type SharedSlice = {
    Buffer: byte[]
    Offset: int
    Length: int
}

/// Read up to `len` bytes directly into caller's shared buffer slice `[dstOff, dstOff + len)`.
let readAtInto (session: NtVfsSession) (handle: int) (offset: int64) (dst: byte[]) (dstOff: int) (len: int) : NtResult<int> =
    if dstOff < 0 || len < 0 || dstOff > dst.Length - len then
        NtErr OffsetOutOfRange
    else
        match readAt session handle offset len with
        | NtErr e -> NtErr e
        | NtOk data ->
            if data.Length > 0 then
                Array.blit data 0 dst dstOff data.Length
            NtOk data.Length

/// Write `len` bytes from a shared buffer slice `[srcOff, srcOff + len)`.
/// When the slice spans the entire shared buffer (`srcOff = 0 && len = src.Length`),
/// passes `src` directly to VfsScope with 0 intermediate byte[] copies.
let writeAtFrom (session: NtVfsSession) (handle: int) (offset: int64) (src: byte[]) (srcOff: int) (len: int) : NtResult<int> =
    if srcOff < 0 || len < 0 || srcOff > src.Length - len then
        NtErr OffsetOutOfRange
    elif len = 0 then
        writeAt session handle offset [||]
    elif srcOff = 0 && len = src.Length then
        writeAt session handle offset src
    else
        let part = Array.zeroCreate<byte> len
        Array.blit src srcOff part 0 len
        writeAt session handle offset part

/// Resize through a whole-file replace, for stores without a truncate hook.
/// Reads only the bytes that are kept; shrinking avoids an extra allocation + copy.
let private truncateByRewrite (grant: VfsScope.Grant) (path: string) (newSize: int) : NtResult<unit> =
    match statFile grant path with
    | NtErr e -> NtErr e
    | NtOk size ->
        let keep = if size < int64 newSize then int size else newSize
        match VfsScope.readRange grant path 0L keep with
        | VfsScope.Err e -> NtErr (Scope e)
        | VfsScope.Ok kept ->
            match statFile grant path with
            | NtErr e -> NtErr e
            | NtOk sizeNow ->
                // A short read or a concurrent resize must not lose data.
                if kept.Length <> keep || sizeNow <> size then
                    NtErr (Scope VfsScope.BackendError)
                else
                    let next =
                        if keep = newSize then kept
                        else
                            let grown = Array.zeroCreate<byte> newSize
                            if keep > 0 then Array.blit kept 0 grown 0 keep
                            grown
                    match VfsScope.write grant path next with
                    | VfsScope.Ok () -> NtOk ()
                    | VfsScope.Err e -> NtErr (Scope e)

let truncate (session: NtVfsSession) (handle: int) (newSize: int64) : NtResult<unit> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        if entry.Mode = OpenRead then
            NtErr (Scope VfsScope.Denied)
        elif newSize < 0L || newSize > int64 maxFileSize then
            NtErr OffsetOutOfRange
        else
            let path = entry.Path
            match VfsScope.truncate session.Grant path newSize with
            | VfsScope.Ok () -> NtOk ()
            | VfsScope.Err VfsScope.BackendError when not (VfsScope.supportsRangeWrites session.Grant) ->
                // VfsScope reports a missing truncate hook as BackendError.
                // Range-write (durable) providers always have the hook, so
                // there the error is real and must not trigger a rewrite.
                truncateByRewrite session.Grant path (int newSize)
            | VfsScope.Err e -> NtErr (Scope e)

let flush (session: NtVfsSession) (handle: int) : NtResult<unit> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        if entry.Mode = OpenRead then
            NtOk ()
        else
            match VfsScope.flush session.Grant with
            | VfsScope.Ok () -> NtOk ()
            | VfsScope.Err e -> NtErr (Scope e)

let closeFile (session: NtVfsSession) (handle: int) : NtResult<unit> =
    match lookupHandle session handle with
    | NtErr e -> NtErr e
    | NtOk entry ->
        entry.Active <- false
        entry.Path <- ""
        NtOk ()

let closeSession (session: NtVfsSession) : unit =
    if not session.Closed then
        session.Closed <- true
        for i = 0 to session.Handles.Length - 1 do
            let e = session.Handles.[i]
            e.Active <- false
            e.Path <- ""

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

/// Multi-sector bulk disk adapter over 4 KiB block callbacks.
/// Full 4 KiB-aligned extents bypass the scratch buffer completely (0 staging copies,
/// 0 read-modify-write) and transfer straight into/from the caller's shared buffer.
type BulkSectorDisk = {
    SectorCount: int64
    ReadExtent: int64 -> int -> byte[] -> int -> bool
    WriteExtent: int64 -> int -> byte[] -> int -> bool
    Flush: unit -> bool
}

let bulkDiskFromBlockOps
    (blockCount: int64)
    (read4k: int64 -> byte[] -> int -> bool)
    (write4k: int64 -> byte[] -> int -> bool)
    (flush: unit -> bool)
    : BulkSectorDisk =
    let maxBlocks = 0x7FFFFFFFFFFFFFFFL / int64 sectorsPerBlock
    let sectorCount =
        if blockCount <= 0L || blockCount > maxBlocks then 0L
        else blockCount * int64 sectorsPerBlock
    let scratch = Array.zeroCreate<byte> blockBytes
    let readExtent (lba: int64) (sectors: int) (dst: byte[]) (dstOff: int) : bool =
        let totalBytes = sectors * ntSectorBytes
        if sectors <= 0 || lba < 0L || lba > sectorCount - int64 sectors ||
           dstOff < 0 || dstOff > dst.Length - totalBytes then false
        else
            let mutable curLba = lba
            let mutable left = sectors
            let mutable off = dstOff
            let mutable ok = true
            while ok && left > 0 do
                let blockIdx = curLba / int64 sectorsPerBlock
                let secInBlock = int (curLba % int64 sectorsPerBlock)
                if secInBlock = 0 && left >= sectorsPerBlock then
                    // Fast path: full 4 KiB block directly into caller buffer (0 copies).
                    ok <- read4k blockIdx dst off
                    curLba <- curLba + int64 sectorsPerBlock
                    left <- left - sectorsPerBlock
                    off <- off + blockBytes
                else
                    let take = min left (sectorsPerBlock - secInBlock)
                    if not (read4k blockIdx scratch 0) then ok <- false
                    else
                        Array.blit scratch (secInBlock * ntSectorBytes) dst off (take * ntSectorBytes)
                        curLba <- curLba + int64 take
                        left <- left - take
                        off <- off + take * ntSectorBytes
            ok
    let writeExtent (lba: int64) (sectors: int) (src: byte[]) (srcOff: int) : bool =
        let totalBytes = sectors * ntSectorBytes
        if sectors <= 0 || lba < 0L || lba > sectorCount - int64 sectors ||
           srcOff < 0 || srcOff > src.Length - totalBytes then false
        else
            let mutable curLba = lba
            let mutable left = sectors
            let mutable off = srcOff
            let mutable ok = true
            while ok && left > 0 do
                let blockIdx = curLba / int64 sectorsPerBlock
                let secInBlock = int (curLba % int64 sectorsPerBlock)
                if secInBlock = 0 && left >= sectorsPerBlock then
                    // Fast path: full 4 KiB block directly from caller buffer (0 copies, 0 RMW).
                    ok <- write4k blockIdx src off
                    curLba <- curLba + int64 sectorsPerBlock
                    left <- left - sectorsPerBlock
                    off <- off + blockBytes
                else
                    let take = min left (sectorsPerBlock - secInBlock)
                    if not (read4k blockIdx scratch 0) then ok <- false
                    else
                        Array.blit src off scratch (secInBlock * ntSectorBytes) (take * ntSectorBytes)
                        ok <- write4k blockIdx scratch 0
                        curLba <- curLba + int64 take
                        left <- left - take
                        off <- off + take * ntSectorBytes
            ok
    let flushDisk () : bool =
        if sectorCount <= 0L then false
        else flush ()
    { SectorCount = sectorCount
      ReadExtent = readExtent
      WriteExtent = writeExtent
      Flush = flushDisk }

// ============================================================================
// Pure validation for the NT disk/media request words handled by NtServices.
// A word is (namespace << 24) | (selector << 20) | payload. Each accepted word
// belongs to exactly one of disk, hive and media; all others have no provider.
// ============================================================================

/// Host disk: namespace 0x3d, selectors 0..4.
let isDiskWord (word: int) : bool =
    word >>> 24 = 0x3d && ((word >>> 20) &&& 15) <= 4

/// Host hive: namespace 0x37, selectors 0..4.
let isHiveWord (word: int) : bool =
    word >>> 24 = 0x37 && ((word >>> 20) &&& 15) <= 4

/// Private media: namespace 0x3d, selectors 5..9, whatever the payload.
let isMediaWord (word: int) : bool =
    let selector = (word >>> 20) &&& 15
    word >>> 24 = 0x3d && selector >= 5 && selector <= 9

/// Installation capacity in sectors: 1..0x7fffffff.
let installCapacityOk (capacity: int64) : bool =
    capacity > 0L && capacity <= 0x7fffffffL

/// Profile capacity in sectors: 1..262144 (128 MiB).
let profileCapacityOk (capacity: int64) : bool =
    capacity > 0L && capacity <= 262144L

/// Decode an installation read payload (count - 1) to 1..8, or 0 if invalid.
let installCount (payload: int) : int =
    if payload >= 0 && payload < 8 then payload + 1 else 0

/// The whole read [first, first + count) lies inside the installation.
/// Subtracting from the bounded capacity cannot overflow; adding could.
let installRangeOk (capacity: int64) (first: int64) (count: int) : bool =
    installCapacityOk capacity && count >= 1 && count <= 8 &&
    first >= 0L && first <= capacity - int64 count

/// The single sector lba lies inside the profile.
let profileLbaOk (capacity: int64) (lba: int) : bool =
    profileCapacityOk capacity && lba >= 0 && int64 lba < capacity

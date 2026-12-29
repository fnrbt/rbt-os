/// One user-approved document folder of a mounted volume, served by the volume's
/// owner to trusted composers in other processes.
///
/// `owner` runs in the process that owns the volume, serialized with all other
/// operations on it. `connect` is its client. It returns an ordinary grant whose
/// every operation is one or more frames to the owner; the owner repeats all
/// checks with a grant of its own and trusts nothing the client says about
/// identity, quotas or revisions.
///
/// The folder is served only while three files in the volume root hold exactly
/// [1; 1]: the immutable tree marker, the volume-wide switch and the folder's own
/// token. A session is bound to the revision and place each had when it began, so
/// rewriting or replacing one ends it, even with equal bytes. Nothing here
/// creates them.
///
/// A frame, in either direction, is
///   0 op, 1 status (0 in requests), 2 zero: u16, 4 session: i64, 12 sequence: i64
/// followed by the fields of the operation, without padding. Integers are little
/// endian; text and blocks have an i32 length. A reply repeats op, session and
/// sequence, and has no fields unless its status is 0.
module MountedDocuments

open VfsScope

/// Largest frame in bytes, each way.
[<Literal>]
let maxFrame = 327680

let private headerBytes = 20
let private maxPathBytes = 8191     // 32 names of 255 bytes and their separators
let private maxData = 319424        // payload that fits beside any path and header
// Lanes from 19 on are handed from a launcher to its workers. The first session on
// one binds it, for as long as the volume is mounted, to that session's approval.
let private ordinaryLanes = 19
let private maxLanes = 22
let private maxOpenFiles = 32       // per session
let private byteQuota = 16777216L
let private entryQuota = 1024

let private opHello = 1
let private opLive = 2
let private opStat = 3
let private opList = 4
let private opReadRange = 5
let private opWrite = 6
let private opWriteRange = 7
let private opTruncate = 8
let private opDelete = 9
let private opMkdir = 10
let private opRename = 11
let private opReplace = 12
let private opFlush = 13
let private opDirectory = 14
let private opCapabilities = 15
let private opProbe = 16
let private opResolve = 17
let private opReadRevision = 18
let private opPublish = 19
let private opOpenFile = 20
let private opFileSize = 21
let private opFileRead = 22
let private opFileClose = 23

let private saveFlag = 1
let private baseFlag = 2

// ---- names ------------------------------------------------------------------

let private treeMarker = "powerbox-tree"

let private folderName (prefix: string) = prefix + "Documents"

let private validPrefix (prefix: string) = prefix = "" || prefix = "inner-" || prefix = "inner-inner-"

let private joinPath (segs: string[]) : string =
    let mutable s = ""
    for i = 0 to segs.Length - 1 do
        s <- if i = 0 then segs.[i] else s + "/" + segs.[i]
    s

/// Components of a path that was already checked.
let private splitPath (path: string) : string[] =
    match VfsScope.validatePath true path with
    | Ok segs -> segs
    | Err _ -> [||]

let private ascii (s: string) : byte[] = Array.init s.Length (fun i -> byte (int s.[i]))

let private sameBytes (a: byte[]) (b: byte[]) =
    let mutable i = 0
    while i < a.Length && i < b.Length && a.[i] = b.[i] do i <- i + 1
    i = a.Length && i = b.Length

// ---- encoding ---------------------------------------------------------------

type private Field =
    | Byte of int
    | Count of int
    | Number of int64
    | Text of string
    | Block of byte[]

let private putInt (b: byte[]) at (n: int) =
    for i = 0 to 3 do b.[at + i] <- byte ((n >>> (8 * i)) &&& 255)

let private putLong (b: byte[]) at (n: int64) =
    putInt b at (int n)
    putInt b (at + 4) (int (n >>> 32))

let private intAt (b: byte[]) at : int =
    int b.[at] ||| (int b.[at + 1] <<< 8) ||| (int b.[at + 2] <<< 16) ||| (int b.[at + 3] <<< 24)

let private longAt (b: byte[]) at : int64 =
    (int64 (intAt b (at + 4)) <<< 32) ||| (int64 (intAt b at) &&& 0xFFFFFFFFL)

let private fieldBytes (field: Field) : int64 =
    match field with
    | Byte _ -> 1L
    | Count _ -> 4L
    | Number _ -> 8L
    | Text s -> 4L + int64 s.Length
    | Block data -> 4L + int64 data.Length

/// A frame of exactly the needed size, or None if that exceeds maxFrame.
let private encode (op: int) (status: int) (session: int64) (sequence: int64) (fields: Field[]) : byte[] option =
    let mutable total = int64 headerBytes
    for i = 0 to fields.Length - 1 do total <- total + fieldBytes fields.[i]
    if total > int64 maxFrame then None
    else
        let b = Array.zeroCreate<byte> (int total)
        b.[0] <- byte op
        b.[1] <- byte status
        putLong b 4 session
        putLong b 12 sequence
        let mutable at = headerBytes
        for i = 0 to fields.Length - 1 do
            match fields.[i] with
            | Byte n -> b.[at] <- byte n
            | Count n -> putInt b at n
            | Number n -> putLong b at n
            | Text s ->
                putInt b at s.Length
                for j = 0 to s.Length - 1 do b.[at + 4 + j] <- byte (int s.[j])
            | Block data ->
                putInt b at data.Length
                Array.blit data 0 b (at + 4) data.Length
            at <- at + int (fieldBytes fields.[i])
        Some b

let private errorCode (e: ScopeError) : int =
    match e with
    | Revoked -> 1
    | InvalidPath -> 2
    | Denied -> 3
    | QuotaExceeded -> 4
    | EntryLimitExceeded -> 5
    | NotFound -> 6
    | AlreadyExists -> 7
    | IsDirectory -> 8
    | NotDirectory -> 9
    | NotEmpty -> 10
    | BackendError -> 11
    | Unsupported -> 12
    | Changed -> 13
    | Conflict -> 14
    | Uncertain -> 15
    | Closed -> 16
    | InvalidRange -> 17

let private errorOf (code: int) : ScopeError option =
    match code with
    | 1 -> Some Revoked
    | 2 -> Some InvalidPath
    | 3 -> Some Denied
    | 4 -> Some QuotaExceeded
    | 5 -> Some EntryLimitExceeded
    | 6 -> Some NotFound
    | 7 -> Some AlreadyExists
    | 8 -> Some IsDirectory
    | 9 -> Some NotDirectory
    | 10 -> Some NotEmpty
    | 11 -> Some BackendError
    | 12 -> Some Unsupported
    | 13 -> Some Changed
    | 14 -> Some Conflict
    | 15 -> Some Uncertain
    | 16 -> Some Closed
    | 17 -> Some InvalidRange
    | _ -> None

// ---- decoding ---------------------------------------------------------------
//
// The first bad field makes the reader unsound for good; later ones then read as
// empty. Nothing decoded may be acted on before `finished` holds.

type private Reader = { Source: byte[]; mutable Position: int; mutable Sound: bool }

let private wellFormed (b: byte[]) =
    not (isNull b) && b.Length >= headerBytes && b.Length <= maxFrame && b.[2] = 0uy && b.[3] = 0uy

let private readerOf (frame: byte[]) : Reader =
    { Source = frame; Position = headerBytes; Sound = true }

let private finished (r: Reader) = r.Sound && r.Position = r.Source.Length

let private require (r: Reader) (condition: bool) = if not condition then r.Sound <- false

/// Can `count` items of at least `least` bytes still follow? Asked before
/// allocating anything for them.
let private holds (r: Reader) (count: int) (least: int) =
    r.Sound && int64 count * int64 least <= int64 (r.Source.Length - r.Position)

/// Start of the next `count` bytes, or -1.
let private take (r: Reader) (count: int) : int =
    if count >= 0 && holds r count 1 then
        let at = r.Position
        r.Position <- at + count
        at
    else
        r.Sound <- false
        -1

let private getByte (r: Reader) : int =
    let at = take r 1
    if at < 0 then 0 else int r.Source.[at]

let private getNumber (r: Reader) : int64 =
    let at = take r 8
    if at < 0 then 0L else longAt r.Source at

/// A length or offset, never negative.
let private getSize (r: Reader) : int64 =
    let n = getNumber r
    require r (n >= 0L)
    if r.Sound then n else 0L

let private getCount (r: Reader) (limit: int) : int =
    let at = take r 4
    let n = if at < 0 then 0 else intAt r.Source at
    require r (n >= 0 && n <= limit)
    if r.Sound then n else 0

let private getBlock (r: Reader) (limit: int) : byte[] =
    let n = getCount r limit
    let at = take r n
    if at < 0 then [||] else Array.sub r.Source at n

let private getText (r: Reader) (limit: int) : string =
    let n = getCount r limit
    let at = take r n
    if at < 0 then ""
    else
        for i = at to at + n - 1 do require r (r.Source.[i] >= 32uy && r.Source.[i] < 127uy)
        if r.Sound then System.String(Array.init n (fun i -> char (int r.Source.[at + i]))) else ""

/// A canonical relative path of `least` to `most` components.
let private getPath (r: Reader) (least: int) (most: int) : string =
    let path = getText r maxPathBytes
    match VfsScope.validatePath true path with
    | Ok segs -> require r (segs.Length >= least && segs.Length <= most && joinPath segs = path)
    | Err _ -> r.Sound <- false
    if r.Sound then path else ""

// ---- fields shared by both sides --------------------------------------------

let private noFields () : Field[] = [||]

let private kindFields (kind: EntryKind) (size: int64) : Field[] =
    match kind with
    | File -> [| Byte 0; Number size |]
    | Dir -> [| Byte 1; Number 0L |]

let private getStat (r: Reader) : Stat =
    let kind = getByte r
    let size = getSize r
    require r (kind = 0 || (kind = 1 && size = 0L))
    { Kind = (if kind = 0 then File else Dir); Size = size }

let private listFields (entries: DirEntry[]) : Field[] =
    let fields = ResizeArray<Field>()
    fields.Add (Count entries.Length)
    for i = 0 to entries.Length - 1 do
        let entry : DirEntry = entries.[i]
        let kind = kindFields entry.Kind entry.Size
        fields.Add kind.[0]
        fields.Add kind.[1]
        fields.Add (Text entry.Name)
    fields.ToArray ()

let private getList (r: Reader) : DirEntry[] =
    let count = getCount r entryQuota
    require r (holds r count 14)
    let entries = ResizeArray<DirEntry>()
    let mutable i = 0
    while r.Sound && i < count do
        let info : Stat = getStat r
        let entry : DirEntry = { Name = getPath r 1 1; Kind = info.Kind; Size = info.Size }
        entries.Add entry
        i <- i + 1
    entries.ToArray ()

let private capabilityFields (caps: DocumentCapabilities) : Field[] =
    let bit held value = if held then value else 0
    [| Byte (bit caps.OpenFile 1 ||| bit caps.ImportBlob 2 ||| bit caps.ReadDocument 4
             ||| bit caps.EditDocument 8 ||| bit caps.CreateTarget 16 ||| bit caps.ReplaceTarget 32) |]

let private getCapabilities (r: Reader) : DocumentCapabilities =
    let bits = getByte r
    require r (bits < 64)
    let has value = (bits &&& value) <> 0
    { OpenFile = has 1
      ImportBlob = has 2
      ReadDocument = has 4
      EditDocument = has 8
      CreateTarget = has 16
      ReplaceTarget = has 32 }

let private stampFields (stamp: DocumentStamp) : Field[] =
    [| Number stamp.Revision; Number stamp.Slot; Number stamp.Length |]

/// A publication as sent. Without HasBase it creates. ParentStamp is the
/// directory the save was approved in, and 0 for an edit.
type private PatchRequest = {
    Target: string
    HasBase: bool
    BaseRevision: int64
    BaseSlot: int64
    ParentStamp: int64
    Patch: DraftPatch
}

/// Everything after the path.
let private patchFields (expected: DocumentStamp option) (parent: int64) (patch: DraftPatch) : Field[] =
    let fields = ResizeArray<Field>()
    let save = if patch.IsSave then saveFlag else 0
    match expected with
    | Some stamp ->
        fields.Add (Byte (save ||| baseFlag))
        fields.Add (Number stamp.Revision)
        fields.Add (Number stamp.Slot)
    | None ->
        fields.Add (Byte save)
        fields.Add (Number 0L)
        fields.Add (Number 0L)
    fields.Add (Number parent)
    fields.Add (Number patch.BaseLength)
    fields.Add (Number patch.FinalLength)
    fields.Add (Count patch.Ranges.Length)
    for i = 0 to patch.Ranges.Length - 1 do
        let range : DraftRange = patch.Ranges.[i]
        fields.Add (Number range.Offset)
        fields.Add (Block range.Bytes)
    fields.ToArray ()

/// Nonempty ranges in ascending order, disjoint and within `length`.
let private getRanges (r: Reader) (length: int64) : DraftRange[] =
    let count = getCount r maxFrame
    require r (holds r count 13)
    let ranges = ResizeArray<DraftRange>()
    let mutable covered = 0L
    let mutable i = 0
    while r.Sound && i < count do
        let offset = getSize r
        let bytes = getBlock r maxFrame
        require r (bytes.Length > 0 && offset >= covered && offset <= length - int64 bytes.Length)
        let range : DraftRange = { Offset = offset; Bytes = bytes }
        ranges.Add range
        covered <- offset + int64 bytes.Length
        i <- i + 1
    ranges.ToArray ()

let private getPatch (r: Reader) : PatchRequest =
    let path = getPath r 1 maxPathDepth
    let flags = getByte r
    let isSave = (flags &&& saveFlag) <> 0
    let hasBase = (flags &&& baseFlag) <> 0
    require r (flags >= 1 && flags <= (saveFlag ||| baseFlag))
    let revision = getNumber r
    let slot = getNumber r
    let parent = getNumber r
    require r ((hasBase || (revision = 0L && slot = 0L)) && (isSave || parent = 0L))
    let kept = getSize r
    let length = getSize r
    require r (kept <= length && (not isSave || kept = 0L))
    let ranges = getRanges r length
    let patch : DraftPatch = { BaseLength = kept; FinalLength = length; Ranges = ranges; IsSave = isSave }
    { Target = path
      HasBase = hasBase
      BaseRevision = revision
      BaseSlot = slot
      ParentStamp = parent
      Patch = patch }

// ---- owner: sessions --------------------------------------------------------

/// A root file that must stay exactly the object, revision and entry it was.
type private Token = { TokenName: string; TokenRevision: int64; TokenSlot: int64 }

/// The folder and everything that made serving it legitimate, as first seen.
type private Approval = { Folder: string; FolderStamp: int64; Tokens: Token[] }

type private Session = {
    Peer: int
    SessionId: int64
    Approved: Approval
    Files: OpenFile option[]
    FileIds: int64[]                    // 0 = free
    mutable LastFile: int64             // ids are never reused in a session
    mutable LastSequence: int64
    mutable IsOpen: bool
    mutable SenderAlive: unit -> bool
    /// What the hooks reported for the commit in progress.
    mutable Committed: DocumentStamp option
}

type private Connection = { State: Session; Access: Grant; Hooks: DocumentHooks }

type private Mount = {
    Volume: Jfs2.Volume
    Lanes: Connection option[]
    Bindings: Approval option[]         // by lane; never set for ordinary ones
    mutable LastSession: int64
}

let private captureToken (hooks: DocumentHooks) (name: string) : Token option =
    let path = [| name |]
    match hooks.Probe path with
    | Ok stamp when stamp.Length = 2L ->
        match hooks.ReadRevision path stamp 0L 2 with
        | Ok data when sameBytes data [| 1uy; 1uy |] ->
            Some { TokenName = name; TokenRevision = stamp.Revision; TokenSlot = stamp.Slot }
        | _ -> None
    | _ -> None

let private captureTokens (hooks: DocumentHooks) (names: string[]) : Token[] option =
    let tokens = ResizeArray<Token>()
    let mutable i = 0
    while i = tokens.Count && i < names.Length do
        match captureToken hooks names.[i] with
        | Some token -> tokens.Add token
        | None -> ()
        i <- i + 1
    if tokens.Count = names.Length then Some (tokens.ToArray ()) else None

let private captureApproval (volume: Jfs2.Volume) (hooks: DocumentHooks) (prefix: string) : ScopeResult<Approval> =
    match captureTokens hooks [| treeMarker; "grants"; prefix + "powerbox" |] with
    | None -> Err Denied
    | Some tokens ->
        let folder = folderName prefix
        match Jfs2.directoryStamp volume [| folder |] with
        | Err e -> Err e
        | Ok stamp ->
            let approval : Approval = { Folder = folder; FolderStamp = stamp; Tokens = tokens }
            Ok approval

let private directoryIs (volume: Jfs2.Volume) (path: string[]) (stamp: int64) : bool =
    match Jfs2.directoryStamp volume path with
    | Ok now -> now = stamp
    | Err _ -> false

/// An unchanged revision has unchanged bytes, so the tokens are not read again.
let private approvalHolds (volume: Jfs2.Volume) (hooks: DocumentHooks) (approval: Approval) : bool =
    let mutable holds = true
    let mutable i = 0
    while holds && i < approval.Tokens.Length do
        let token = approval.Tokens.[i]
        match hooks.Probe [| token.TokenName |] with
        | Ok stamp -> holds <- stamp.Revision = token.TokenRevision && stamp.Slot = token.TokenSlot
        | Err _ -> holds <- false
        i <- i + 1
    holds && directoryIs volume [| approval.Folder |] approval.FolderStamp

/// What a new session on the lane may serve. A bound lane never gets anything but
/// its first approval, and nothing at all once that has ended.
let private approve (mount: Mount) (lane: int) (alive: unit -> bool) (prefix: string) : ScopeResult<Approval> =
    let hooks : DocumentHooks = Jfs2.documentHooks mount.Volume alive
    match mount.Bindings.[lane] with
    | None -> captureApproval mount.Volume hooks prefix
    | Some bound ->
        if bound.Folder = folderName prefix && approvalHolds mount.Volume hooks bound then Ok bound
        else Err Denied

let private establish (volume: Jfs2.Volume) (peer: int) (id: int64) (sequence: int64) (alive: unit -> bool) (approval: Approval) : ScopeResult<Connection> =
    let state : Session =
        { Peer = peer
          SessionId = id
          Approved = approval
          Files = Array.create maxOpenFiles None
          FileIds = Array.zeroCreate<int64> maxOpenFiles
          LastFile = 0L
          LastSequence = sequence
          IsOpen = true
          SenderAlive = alive
          Committed = None }
    // Pure: the volume asks it while publishing. The approval needs I/O and is
    // checked when a request starts; nothing else runs until it ends.
    let live () = state.IsOpen && state.SenderAlive ()
    // `stillLive` covers the provider, and so `live`.
    let recording (stillLive: unit -> bool) : DocumentHooks =
        let hooks : DocumentHooks = Jfs2.documentHooks volume stillLive
        { hooks with
            Publish = (fun path expected patch authorize ->
                match hooks.Publish path expected patch authorize with
                | Err e -> Err e
                | Ok committed ->
                    state.Committed <- Some committed
                    Ok committed) }
    let provider =
        Jfs2.provider volume
        |> VfsScope.withLiveness live
        |> VfsScope.withSessionDocumentHooks recording
    match VfsScope.issueRootGrant provider (int64 peer) approval.Folder ReadWrite byteQuota entryQuota with
    | Err e -> Err e
    | Ok grant ->
        let connection : Connection =
            { State = state; Access = grant; Hooks = Jfs2.documentHooks volume live }
        Ok connection

// Authority ends first, so nothing released below can still be used.
let private disconnect (c: Connection) : unit =
    let s = c.State
    s.IsOpen <- false
    VfsScope.revoke c.Access
    for i = 0 to s.Files.Length - 1 do
        match s.Files.[i] with
        | Some file ->
            s.Files.[i] <- None
            s.FileIds.[i] <- 0L
            VfsScope.closeOpenFile file
        | None -> ()

let private vacate (mount: Mount) (lane: int) : unit =
    match mount.Lanes.[lane] with
    | Some connection ->
        mount.Lanes.[lane] <- None
        disconnect connection
    | None -> ()

/// Asked before every request.
let private stillGranted (volume: Jfs2.Volume) (c: Connection) : bool =
    VfsScope.isLive c.Access && approvalHolds volume c.Hooks c.State.Approved

// ---- owner: operations ------------------------------------------------------

/// Volume path of a checked session path.
let private storePath (c: Connection) (path: string) : string[] =
    Array.append [| c.State.Approved.Folder |] (splitPath path)

let private answer (result: ScopeResult<'T>) (fields: 'T -> Field[]) : ScopeResult<Field[]> =
    match result with
    | Ok value -> Ok (fields value)
    | Err e -> Err e

/// False for a directory with more entries than a session may hold, before a
/// listing allocates them. Any other problem is left for the listing to report.
let private listable (volume: Jfs2.Volume) (path: string[]) : bool =
    let mutable id = Jfs2.RootId
    let mutable found = true
    let mutable i = 0
    while found && i < path.Length do
        match Jfs2.lookup volume id (ascii path.[i]) with
        | Result.Ok next -> id <- next
        | Result.Error _ -> found <- false
        i <- i + 1
    if not found then true
    else
        match Jfs2.stat volume id with
        | Result.Ok info -> info.Kind <> Jfs2.DirectoryKind || info.Size <= int64 entryQuota
        | Result.Error _ -> true

let private resolveIn (volume: Jfs2.Volume) (c: Connection) (revision: int64) : ScopeResult<Field[]> =
    match Jfs2.resolveRevision volume revision with
    | Err e -> Err e
    | Ok segs ->
        if segs.Length < 2 || segs.[0] <> c.State.Approved.Folder then Err Denied
        else
            let path = joinPath (Array.sub segs 1 (segs.Length - 1))
            match VfsScope.validatePath false path with
            | Ok _ -> Ok [| Text path |]
            | Err e -> Err e

/// Read only if `path` is at `revision` now. Zero bytes still check that.
let private readRevisionAt (c: Connection) (path: string) (revision: int64) (offset: int64) (count: int) : ScopeResult<byte[]> =
    let target = storePath c path
    match c.Hooks.Probe target with
    | Err e -> Err e
    | Ok stamp ->
        if stamp.Revision <> revision then Err Changed
        elif offset > stamp.Length - int64 count then Err InvalidRange
        else c.Hooks.ReadRevision target stamp offset count

let private applyPatch (draft: Draft) (patch: DraftPatch) : ScopeResult<unit> =
    let mutable result = VfsScope.truncateDraft draft patch.BaseLength
    let mutable i = -1
    let mutable more = true
    while more && i < patch.Ranges.Length do
        match result with
        | Err _ -> more <- false
        | Ok () ->
            if i < 0 then result <- VfsScope.truncateDraft draft patch.FinalLength
            else result <- VfsScope.writeDraft draft patch.Ranges.[i].Offset patch.Ranges.[i].Bytes
            i <- i + 1
    result

let private commitPatch (c: Connection) (patch: DraftPatch) (begun: ScopeResult<Draft>) : ScopeResult<Field[]> =
    match begun with
    | Err e -> Err e
    | Ok draft ->
        let s = c.State
        s.Committed <- None
        let result =
            match applyPatch draft patch with
            | Ok () -> VfsScope.commitDraft draft
            | Err e -> Err e
        let committed = s.Committed
        s.Committed <- None
        match result with
        | Err e ->
            VfsScope.abortDraft draft
            Err e
        | Ok () ->
            match committed with
            | Some stamp -> Ok (stampFields stamp)
            | None -> Err Uncertain

/// An edit follows its object through renames, so only the revision binds it. A
/// save was approved for one directory entry and is bound to that as well.
let private checkBase (volume: Jfs2.Volume) (c: Connection) (request: PatchRequest) : ScopeResult<unit> =
    let target = storePath c request.Target
    let isSave = request.Patch.IsSave
    if isSave && not (directoryIs volume (Array.sub target 0 (target.Length - 1)) request.ParentStamp) then Err Conflict
    elif not request.HasBase then Ok ()
    else
        match c.Hooks.Probe target with
        | Err e -> Err e
        | Ok stamp ->
            if stamp.Revision = request.BaseRevision && (not isSave || stamp.Slot = request.BaseSlot) then Ok ()
            else Err Conflict

/// Check and commit in this one call; the owner runs nothing in between.
let private publishPatch (volume: Jfs2.Volume) (c: Connection) (request: PatchRequest) : ScopeResult<Field[]> =
    let holder = VfsScope.grantHolder c.Access
    match checkBase volume c request with
    | Err e -> Err e
    | Ok () ->
        if request.Patch.IsSave then
            let mode = if request.HasBase then ReplaceExisting else CreateOnly
            match VfsScope.openSaveTarget c.Access holder request.Target mode with
            | Err e -> Err e
            | Ok target ->
                let result = commitPatch c request.Patch (VfsScope.beginSave target)
                VfsScope.closeSaveTarget target
                result
        else
            match VfsScope.openDocument c.Access holder request.Target ReadWrite with
            | Err e -> Err e
            | Ok document ->
                let result = commitPatch c request.Patch (VfsScope.beginDraft document)
                VfsScope.closeDocument document
                result

/// Position of a file id, or of a free place for id 0; -1 if there is none.
let private fileIndex (s: Session) (id: int64) : int =
    let mutable i = 0
    while i < s.FileIds.Length && s.FileIds.[i] <> id do i <- i + 1
    if i < s.FileIds.Length then i else -1

let private openLive (c: Connection) (path: string) : ScopeResult<Field[]> =
    let s = c.State
    let index = fileIndex s 0L
    if index < 0 then Err QuotaExceeded
    else
        match VfsScope.openFile c.Access (VfsScope.grantHolder c.Access) path with
        | Err e -> Err e
        | Ok file ->
            s.LastFile <- s.LastFile + 1L
            s.FileIds.[index] <- s.LastFile
            s.Files.[index] <- Some file
            Ok [| Number s.LastFile |]

let private withFile (c: Connection) (id: int64) (action: OpenFile -> ScopeResult<Field[]>) : ScopeResult<Field[]> =
    let index = if id <= 0L then -1 else fileIndex c.State id
    if index < 0 then Err Closed
    else
        match c.State.Files.[index] with
        | Some file -> action file
        | None -> Err Closed

let private closeLive (c: Connection) (id: int64) : ScopeResult<Field[]> =
    withFile c id (fun file ->
        let index = fileIndex c.State id
        c.State.Files.[index] <- None
        c.State.FileIds.[index] <- 0L
        VfsScope.closeOpenFile file
        Ok [||])

/// Decode one request completely, then run it through the session's own grant.
let private perform (volume: Jfs2.Volume) (c: Connection) (op: int) (r: Reader) : ScopeResult<Field[]> =
    let grant = c.Access
    let whenSound (action: unit -> ScopeResult<Field[]>) : ScopeResult<Field[]> =
        if finished r then action () else Err InvalidRange
    // `least` = 0 admits the folder itself.
    let onPath (least: int) (action: string -> ScopeResult<Field[]>) : ScopeResult<Field[]> =
        let path = getPath r least maxPathDepth
        whenSound (fun () -> action path)
    if op = opLive then whenSound (fun () -> Ok [||])
    elif op = opStat then
        onPath 0 (fun path -> answer (VfsScope.stat grant path) (fun (info: Stat) -> kindFields info.Kind info.Size))
    elif op = opList then
        onPath 0 (fun path ->
            if listable volume (storePath c path) then answer (VfsScope.list grant path) listFields
            else Err EntryLimitExceeded)
    elif op = opReadRange then
        let path = getPath r 1 maxPathDepth
        let offset = getSize r
        let count = getCount r maxData
        whenSound (fun () -> answer (VfsScope.readRange grant path offset count) (fun data -> [| Block data |]))
    elif op = opWrite then
        let path = getPath r 1 maxPathDepth
        let data = getBlock r maxData
        whenSound (fun () -> answer (VfsScope.write grant path data) noFields)
    elif op = opWriteRange then
        let path = getPath r 1 maxPathDepth
        let offset = getSize r
        let data = getBlock r maxData
        whenSound (fun () -> answer (VfsScope.writeRange grant path offset data) (fun n -> [| Count n |]))
    elif op = opTruncate then
        let path = getPath r 1 maxPathDepth
        let size = getSize r
        whenSound (fun () -> answer (VfsScope.truncate grant path size) noFields)
    elif op = opDelete then onPath 1 (fun path -> answer (VfsScope.delete grant path) noFields)
    elif op = opMkdir then onPath 1 (fun path -> answer (VfsScope.mkdir grant path) noFields)
    elif op = opRename || op = opReplace then
        let source = getPath r 1 maxPathDepth
        let target = getPath r 1 maxPathDepth
        whenSound (fun () ->
            if op = opRename then answer (VfsScope.rename grant source target) noFields
            else answer (VfsScope.renameReplace grant source target) noFields)
    elif op = opFlush then whenSound (fun () -> answer (VfsScope.flush grant) noFields)
    elif op = opDirectory then
        onPath 0 (fun path ->
            answer (Jfs2.directoryStamp volume (storePath c path)) (fun stamp -> [| Number stamp |]))
    elif op = opCapabilities then
        onPath 1 (fun path -> answer (VfsScope.documentCapabilities grant path) capabilityFields)
    elif op = opProbe then onPath 1 (fun path -> answer (c.Hooks.Probe (storePath c path)) stampFields)
    elif op = opResolve then
        let revision = getNumber r
        whenSound (fun () -> resolveIn volume c revision)
    elif op = opReadRevision then
        let path = getPath r 1 maxPathDepth
        let revision = getNumber r
        let offset = getSize r
        let count = getCount r maxData
        whenSound (fun () -> answer (readRevisionAt c path revision offset count) (fun data -> [| Block data |]))
    elif op = opPublish then
        let request = getPatch r
        whenSound (fun () -> publishPatch volume c request)
    elif op = opOpenFile then onPath 1 (fun path -> openLive c path)
    elif op = opFileSize then
        let id = getNumber r
        whenSound (fun () ->
            withFile c id (fun file -> answer (VfsScope.openFileSize file) (fun size -> [| Number size |])))
    elif op = opFileRead then
        let id = getNumber r
        let offset = getSize r
        let count = getCount r maxData
        whenSound (fun () ->
            withFile c id (fun file ->
                answer (VfsScope.readOpenFile file offset count) (fun data -> [| Block data |])))
    elif op = opFileClose then
        let id = getNumber r
        whenSound (fun () -> closeLive c id)
    else Err InvalidRange

// ---- owner: dispatch --------------------------------------------------------

/// Replace whatever the lane served. Sessions of exited processes go too.
let private hello (mount: Mount) (lane: int) (sender: int) (alive: unit -> bool) (sequence: int64) (r: Reader) : ScopeResult<Field[]> =
    let prefix = getText r 12
    if not (finished r && validPrefix prefix && sequence > 0L) then Err InvalidRange
    else
        vacate mount lane
        for i = 0 to mount.Lanes.Length - 1 do
            match mount.Lanes.[i] with
            | Some other when not (other.State.SenderAlive ()) -> vacate mount i
            | _ -> ()
        mount.LastSession <- mount.LastSession + 1L
        match approve mount lane alive prefix with
        | Err e -> Err e
        | Ok approval ->
            match establish mount.Volume sender mount.LastSession sequence alive approval with
            | Err e -> Err e
            | Ok connection ->
                mount.Lanes.[lane] <- Some connection
                if lane >= ordinaryLanes then mount.Bindings.[lane] <- Some approval
                Ok [| Number mount.LastSession |]

let private request (mount: Mount) (lane: int) (sender: int) (alive: unit -> bool) (session: int64) (sequence: int64) (op: int) (r: Reader) : ScopeResult<Field[]> =
    match mount.Lanes.[lane] with
    | None -> Err Revoked
    | Some connection ->
        let s = connection.State
        // A stale or replayed frame must not disturb the session that is there.
        if s.Peer <> sender || s.SessionId <> session || sequence <> s.LastSequence + 1L then Err Revoked
        else
            s.LastSequence <- sequence
            s.SenderAlive <- alive
            if stillGranted mount.Volume connection then perform mount.Volume connection op r
            else
                vacate mount lane
                Err Revoked

let private respond (op: int) (session: int64) (sequence: int64) (result: ScopeResult<Field[]>) : byte[] =
    let refuse (e: ScopeError) : byte[] =
        match encode op (errorCode e) session sequence [||] with
        | Some frame -> frame
        | None -> [||]
    match result with
    | Err e -> refuse e
    | Ok fields ->
        match encode op 0 session sequence fields with
        | Some frame -> frame
        // Only a listing can be this long.
        | None -> refuse QuotaExceeded

/// Call once per mounted volume, in the process that owns it. The dispatcher takes
/// the authenticated lane and sender of a frame, a pure check that the sender still
/// runs, and the frame; it returns the reply. Calls must be serialized with all
/// other operations on the volume.
let owner (volume: Jfs2.Volume) : (int -> int -> (unit -> bool) -> byte[] -> byte[]) =
    let mount : Mount =
        { Volume = volume
          Lanes = Array.create maxLanes None
          Bindings = Array.create maxLanes None
          LastSession = 0L }
    fun lane sender senderAlive packet ->
        if not (wellFormed packet) then respond 0 0L 0L (Err InvalidRange)
        else
            let op = int packet.[0]
            let session = longAt packet 4
            let sequence = longAt packet 12
            let result =
                if packet.[1] <> 0uy then Err InvalidRange
                elif lane < 0 || lane >= maxLanes || sender <= 0 || not (senderAlive ()) then Err Revoked
                elif op <> opHello then
                    request mount lane sender senderAlive session sequence op (readerOf packet)
                elif session <> 0L then Err InvalidRange
                else hello mount lane sender senderAlive sequence (readerOf packet)
            respond op session sequence result

/// Audit a volume before it is activated. Directories are allowed only if the tree
/// marker is present, and then only the three document folders. Any error refuses
/// the volume.
let auditRoot (volume: Jfs2.Volume) : bool =
    match Jfs2.rootMarker volume (ascii treeMarker) [| 1uy; 1uy |] with
    | Result.Error _ -> false
    | Result.Ok marked ->
        let isFolder (name: byte[]) (prefix: string) = sameBytes name (ascii (folderName prefix))
        let allowed (name: byte[]) =
            marked && (isFolder name "" || isFolder name "inner-" || isFolder name "inner-inner-")
        match Jfs2.auditRoot volume allowed with
        | Result.Ok () -> true
        | Result.Error _ -> false

// ---- client: transport ------------------------------------------------------

type private Link = {
    Send: byte[] -> byte[] option
    mutable LinkSession: int64
    mutable LinkSequence: int64
    /// Never cleared: the grant is dead for good.
    mutable Lost: bool
}

/// The request may have run, and later replies can no longer be matched.
let private lose (link: Link) : ScopeResult<'T> =
    link.Lost <- true
    Err Uncertain

let private answers (op: int) (link: Link) (reply: byte[]) =
    wellFormed reply && int reply.[0] = op && longAt reply 4 = link.LinkSession && longAt reply 12 = link.LinkSequence

/// One request and its reply, never retried. QuotaExceeded without sending if the
/// request does not fit into a frame.
let private call (link: Link) (op: int) (fields: Field[]) (decode: Reader -> 'T) : ScopeResult<'T> =
    if link.Lost then Err Revoked
    else
        match encode op 0 link.LinkSession (link.LinkSequence + 1L) fields with
        | None -> Err QuotaExceeded
        | Some frame ->
            link.LinkSequence <- link.LinkSequence + 1L
            match link.Send frame with
            | Some reply when answers op link reply ->
                let r = readerOf reply
                let status = int reply.[1]
                if status = 0 then
                    let value = decode r
                    if finished r then Ok value else lose link
                else
                    match errorOf status with
                    | Some e when finished r ->
                        if e = Revoked || e = Uncertain then link.Lost <- true
                        Err e
                    | _ -> lose link
            | _ -> lose link

/// Decoder of a reply without fields.
let private nothing (_: Reader) : unit = ()

let private pathText (segs: string[]) : ScopeResult<string> =
    let path = joinPath segs
    match VfsScope.validatePath true path with
    | Ok parts when parts.Length = segs.Length -> Ok path
    | _ -> Err InvalidPath

let private callAt (link: Link) (op: int) (segs: string[]) (rest: Field[]) (decode: Reader -> 'T) : ScopeResult<'T> =
    match pathText segs with
    | Err e -> Err e
    | Ok path -> call link op (Array.append [| Text path |] rest) decode

/// Read `count` bytes in as many requests as needed, stopping at a short one.
/// Memory is only used for bytes that arrived.
let private gather (readAt: int64 -> int -> ScopeResult<byte[]>) (offset: int64) (count: int) : ScopeResult<byte[]> =
    let first = min count maxData
    match readAt offset first with
    | Err e -> Err e
    | Ok head ->
        if first = count || head.Length < first then Ok head
        else
            let parts = ResizeArray<byte[]>()
            parts.Add head
            let mutable total = head.Length
            let mutable more = true
            let mutable failed : ScopeError option = None
            while more && total < count do
                let want = min maxData (count - total)
                match readAt (offset + int64 total) want with
                | Err e ->
                    failed <- Some e
                    more <- false
                | Ok part ->
                    parts.Add part
                    total <- total + part.Length
                    more <- part.Length = want
            match failed with
            | Some e -> Err e
            | None ->
                let data = Array.zeroCreate<byte> total
                let mutable at = 0
                for i = 0 to parts.Count - 1 do
                    Array.blit parts.[i] 0 data at parts.[i].Length
                    at <- at + parts.[i].Length
                Ok data

// ---- client: provider -------------------------------------------------------

let private directoryStamp (link: Link) (segs: string[]) : ScopeResult<int64> =
    callAt link opDirectory segs [||] getNumber

let private getStamp (link: Link) (r: Reader) : DocumentStamp =
    let revision = getNumber r
    let slot = getNumber r
    let length = getSize r
    { Revision = revision
      Slot = slot
      Length = length
      Resolve = (fun () ->
        call link opResolve [| Number revision |] (fun reply -> splitPath (getPath reply 1 maxPathDepth))) }

let private probe (link: Link) (segs: string[]) : ScopeResult<DocumentStamp> =
    callAt link opProbe segs [||] (getStamp link)

let private readRevision (link: Link) (segs: string[]) (stamp: DocumentStamp) (offset: int64) (count: int) : ScopeResult<byte[]> =
    gather (fun at n ->
        callAt link opReadRevision segs [| Number stamp.Revision; Number at; Count n |] (fun r -> getBlock r n)) offset count

/// A whole file of at most `limit` bytes. Every part is of the same revision, so
/// this is a consistent copy however many frames it takes.
let private snapshot (link: Link) (segs: string[]) (limit: int) : ScopeResult<byte[]> =
    match probe link segs with
    | Err e -> Err e
    | Ok stamp ->
        if stamp.Length > int64 limit then Err QuotaExceeded
        else
            match readRevision link segs stamp 0L (int stamp.Length) with
            | Ok data when int64 data.Length <> stamp.Length -> Err BackendError
            | result -> result

/// Returns the written prefix, which is short if a later part failed.
let private writeParts (link: Link) (segs: string[]) (offset: int64) (data: byte[]) : ScopeResult<int> =
    let mutable written = 0
    let mutable more = true
    let mutable failed : ScopeError option = None
    while more do
        let want = min maxData (data.Length - written)
        let part = if want = data.Length then data else Array.sub data written want
        match callAt link opWriteRange segs [| Number (offset + int64 written); Block part |] (fun r -> getCount r want) with
        | Err e ->
            failed <- Some e
            more <- false
        | Ok n ->
            written <- written + n
            more <- n = want && written < data.Length
    match failed with
    | Some e when written = 0 -> Err e
    | _ -> Ok written

/// Stamps never repeat in a mount. If the parent has the stamp read here both when
/// `authorize` finds it to be the approved directory and when the owner commits,
/// then it was that directory throughout.
let private publish (link: Link) (stillLive: unit -> bool) (segs: string[]) (expected: DocumentStamp option) (patch: DraftPatch) (authorize: unit -> ScopeResult<unit>) : ScopeResult<DocumentStamp> =
    let parent =
        if patch.IsSave && segs.Length > 0 then directoryStamp link (Array.sub segs 0 (segs.Length - 1)) else Ok 0L
    match parent with
    | Err e -> Err e
    | Ok stamp ->
        let fields = patchFields expected stamp patch
        match authorize () with
        | Err e -> Err e
        | Ok () ->
            if stillLive () then callAt link opPublish segs fields (getStamp link) else Err Revoked

let private openRemote (link: Link) (segs: string[]) : ScopeResult<LiveFile> =
    match callAt link opOpenFile segs [||] getNumber with
    | Err e -> Err e
    | Ok id ->
        let readAt (offset: int64) (count: int) : ScopeResult<byte[]> =
            call link opFileRead [| Number id; Number offset; Count count |] (fun r -> getBlock r count)
        let file : LiveFile =
            { SizeNow = (fun () -> call link opFileSize [| Number id |] getSize)
              ReadAt = (fun offset count -> gather readAt offset count)
              Release = (fun () -> call link opFileClose [| Number id |] nothing |> ignore) }
        Ok file

let private remoteHooks (link: Link) (stillLive: unit -> bool) : DocumentHooks =
    { Capabilities = (fun segs ->
        match callAt link opCapabilities segs [||] getCapabilities with
        | Ok caps -> caps
        | Err _ -> VfsScope.noDocumentCapabilities)
      Probe = (fun segs -> probe link segs)
      ReadRevision = (fun segs stamp offset count -> readRevision link segs stamp offset count)
      Publish = (fun segs expected patch authorize -> publish link stillLive segs expected patch authorize)
      OpenLive = (fun segs -> openRemote link segs)
      Import = (fun segs limit -> snapshot link segs limit) }

let private succeeded (result: ScopeResult<unit>) : bool =
    match result with
    | Ok () -> true
    | Err _ -> false

let private remoteProvider (link: Link) : Provider =
    let store : BackingStore =
        { Stat = (fun segs -> callAt link opStat segs [||] getStat)
          List = (fun segs -> callAt link opList segs [||] getList)
          ReadFile = (fun segs -> snapshot link segs (int byteQuota))
          WriteFile = (fun segs data ->
            if data.Length > maxData then Err QuotaExceeded
            else callAt link opWrite segs [| Block data |] nothing)
          Delete = (fun segs -> callAt link opDelete segs [||] nothing)
          Mkdir = (fun segs -> callAt link opMkdir segs [||] nothing) }
    let move (op: int) (source: string[]) (target: string[]) : ScopeResult<unit> =
        match pathText target with
        | Err e -> Err e
        | Ok path -> callAt link op source [| Text path |] nothing
    let readRange (segs: string[]) (offset: int64) (count: int) : ScopeResult<byte[]> =
        gather (fun at n ->
            callAt link opReadRange segs [| Number at; Count n |] (fun r -> getBlock r n)) offset count
    let anchor (segs: string[]) : ScopeResult<unit -> bool> =
        match directoryStamp link segs with
        | Err e -> Err e
        | Ok stamp ->
            Ok (fun () ->
                match directoryStamp link segs with
                | Ok now -> now = stamp
                | Err _ -> false)
    VfsScope.createDurableProvider
        store
        (fun source target -> move opRename source target)
        (fun segs size -> callAt link opTruncate segs [| Number size |] nothing)
        readRange
        (fun segs offset data -> writeParts link segs offset data)
        (fun source target -> move opReplace source target)
        (fun () -> succeeded (call link opFlush [||] nothing))
    |> VfsScope.withLiveness (fun () -> succeeded (call link opLive [||] nothing))
    |> VfsScope.withDirectoryAnchor anchor
    |> VfsScope.withSessionDocumentHooks (fun stillLive -> remoteHooks link stillLive)

/// Open a session for the folder `prefix` names and return a grant on it, with the
/// quotas the owner enforces. `exchange` carries one frame to the owner and back on
/// a lane used by nobody else; None means that the outcome is unknown. The first
/// lost or malformed reply, or a revocation, ends the grant permanently.
let connect (exchange: byte[] -> byte[] option) (prefix: string) : Grant option =
    if not (validPrefix prefix) then None
    else
        let link : Link = { Send = exchange; LinkSession = 0L; LinkSequence = 0L; Lost = false }
        match call link opHello [| Text prefix |] getNumber with
        | Ok session when session > 0L ->
            link.LinkSession <- session
            match VfsScope.issueRootGrant (remoteProvider link) 1L "" ReadWrite byteQuota entryQuota with
            | Ok grant -> Some grant
            | Err _ -> None
        | _ -> None

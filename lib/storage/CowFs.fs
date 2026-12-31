module CowFs

// A copy-on-write filesystem in one BlockTree. One owner serializes all calls,
// including those through named roots. Each operation is one transaction, so
// metadata and data commit together and every success is already durable.
//
// Each root (the primary, every snapshot and every branch) has its own version:
//
//   00                          -> signature with version, next id
//
// Version 1, where a directory entry is the inode:
//   01 | parent id | ASCII name -> kind, id, length
//   02 | file id   | extent     -> 1 to extentSize bytes
//
// Version 2, where objects stand alone and entries link to them:
//   02 | stream id | extent     -> as in version 1; the default stream of a
//                                  file has the id of the file
//   03 | object id              -> kind, link count, parent of a directory,
//                                  length of the default stream
//   04 | parent id | fold name  -> kind, object id, name
//   05 | stream id              -> owner, attached, length, name
//   06 | object id | fold name  -> id of a named stream
//   07 | object id | tag        -> metadata blob
//   08 | id                     -> orphan: 0 an object, 1 a named stream
//
// A name in a key is UTF-16LE. A name in a value takes one byte per unit if
// every unit fits, as bit 1 of the kind or attached byte tells.
//
// Integers are big endian, so a directory or stream is one contiguous range.
// A missing extent, or the missing end of a short one, reads as zero. No extent
// holds bytes beyond the stream length: growing only changes the length.
//
// Version 1 is read in place. The first edit of a writable root upgrades that
// root alone, in the same transaction; a read-only root keeps its version for
// ever. Upgrading keeps ids, so extents do not move. format writes an empty
// version 2 root, so version 1 is found only on existing media.
//
// An object without links, or a stream removed from its object, lives on while
// it is retained. Its orphan marker commits with the removal, so whatever a
// crash leaves behind is reclaimed when the root is next opened for writing.

// Exactly the payload of one BlockTree overflow page.
let private extentSize = 4056
let private maxInt64 = 0x7fffffffffffffffL
let rootId = 1L
let private maxNameBytes = 510

// The longest byte[] which can be allocated.
#if RBT
let private maxArray = 0x7fffffffL
#else
let private maxArray = int64 System.Array.MaxLength
#endif

// "CowFs" and two reserved bytes; the format version follows.
let private signature = [| 67uy; 111uy; 119uy; 70uy; 115uy; 0uy; 0uy |]
let private superKey = [| 0uy |]

type ObjectInfo = { Id: int64; Directory: bool; Links: int; Length: int64 }
type Entry = { Name: byte[]; Info: ObjectInfo }
/// The default stream has an empty name and the id of its file.
type StreamInfo = { Name: byte[]; Id: int64; Length: int64 }

/// What a path or a document is about to do: read or write a range of a stream,
/// given as offset and count, or change a directory. An empty range at 0 only
/// asks whether that kind of access is shared at all.
type Access =
    | ReadData of int64 * int64
    | WriteData of int64 * int64
    | ReplaceEntry
    | CreateEntry

type private Ref = { Held: int64; mutable Count: int }

// One observed state of a stream or of a directory entry. The first committed
// change ends it, and the next observer gets another serial.
//   stream: Subject is its id, Within the object which owns it, no Spelling
//   entry:  Subject is the directory, Spelling the folded name
type private Watch = { Serial: int64; Subject: int64; Within: int64; Spelling: byte[]; mutable Current: bool }

// What all views of one root share: its references, its watches, the access
// policy of its owner, and whether version 2 has been read from a committed
// root. A root never returns to version 1. There is at most one watch for each
// observed stream and existing entry, and serials are never reused.
type private RootState = {
    Refs: ResizeArray<Ref>
    Streams: ResizeArray<Watch>
    Slots: ResizeArray<Watch>
    mutable LastSerial: int64
    mutable Policy: (int64 -> int64 -> Access -> bool) option
    mutable Upgraded: bool
}

// Lets a publication be called off until the superblock is written. Permit is
// set only while one is under way, and Begun once its outcome is out of reach.
type private Gate = { mutable Permit: (unit -> bool) option; mutable Begun: bool }

// All open views of one named root share a token. Dropping the root kills the
// token, so an old view can never bind to a later root of the same name.
type private Token = { Root: byte[]; Writable: bool; State: RootState; mutable Live: bool; mutable Views: int }
type private Core = {
    Db: BlockTree.Database
    Device: BlockClient.Device
    Gate: Gate
    Primary: RootState
    Tokens: ResizeArray<Token>
    mutable Mounted: bool
}

/// The primary filesystem (no token) or a view of one named root.
type Volume = private { Core: Core; Token: Token option; mutable Open: bool }

/// One transaction on one root. It is dead once the atomic callback returns.
type Tx = private {
    Store: BlockTree.Transaction
    Shared: RootState
    mutable Version: int
    // The error of an edit which failed part way. The transaction can then
    // only fail, even if the callback ignores that error.
    mutable Broken: VfsScope.ScopeError option
    // The watches which end if this transaction commits.
    mutable Changed: ResizeArray<Watch> option
}

// A detached object has no names. Parent is 0 for it and for every file.
type private Node = { Inode: int64; Dir: bool; Names: int; Parent: int64; Size: int64 }
// A version 1 entry holds the whole node.
type private Link = { Target: int64; IsDir: bool; Label: byte[]; Known: Node option }
type private Slot = { Folded: byte[]; Found: Link option }
type private Fork = { Number: int64; Owner: int64; Attached: bool; Extent: int64; Title: byte[] }
type private ForkSlot = { ForkKey: byte[]; Stream: Fork option }
type private Data = Default of Node | Named of Fork

// ---------------------------------------------------------------------------
// Results. Private code uses Result; the path functions use ScopeResult.
// ---------------------------------------------------------------------------

let private scopeError (e: BlockTree.ErrorCode) : VfsScope.ScopeError =
    match e with
    | BlockTree.Storage BlockClient.Revoked | BlockTree.Closed -> VfsScope.Revoked
    | BlockTree.Storage BlockClient.Denied | BlockTree.ReadOnly -> VfsScope.Denied
    | BlockTree.Full -> VfsScope.QuotaExceeded
    | BlockTree.Conflict -> VfsScope.AlreadyExists
    | BlockTree.Uncertain -> VfsScope.Uncertain
    | _ -> VfsScope.BackendError

let private tree (r: Result<'a, BlockTree.ErrorCode>) : Result<'a, VfsScope.ScopeError> =
    match r with
    | Ok x -> Ok x
    | Error e -> Error (scopeError e)

let private scoped (r: Result<'a, VfsScope.ScopeError>) : VfsScope.ScopeResult<'a> =
    match r with
    | Ok x -> VfsScope.Ok x
    | Error e -> VfsScope.Err e

let private outcome (problem: VfsScope.ScopeError option) : Result<unit, VfsScope.ScopeError> =
    match problem with
    | Some e -> Error e
    | None -> Ok ()

let private andThen (next: 'a -> Result<'b, VfsScope.ScopeError>) (r: Result<'a, VfsScope.ScopeError>)
    : Result<'b, VfsScope.ScopeError> =
    match r with
    | Ok x -> next x
    | Error e -> Error e

let private each (items: ResizeArray<'a>) (action: 'a -> Result<unit, VfsScope.ScopeError>) : Result<unit, VfsScope.ScopeError> =
    let mutable problem : VfsScope.ScopeError option = None
    let mutable i = 0
    while i < items.Count && problem.IsNone do
        match action items.[i] with
        | Error e -> problem <- Some e
        | Ok () -> i <- i + 1
    outcome problem

// ---------------------------------------------------------------------------
// Names
// ---------------------------------------------------------------------------

let private equal (a: byte[]) (b: byte[]) =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        while i < a.Length && a.[i] = b.[i] do i <- i + 1
        i = a.Length

// 1 to 255 UTF-16LE units without NUL or either slash, and not "." or "..".
// Units need not form valid text: nothing here interprets the others.
let private validWide (name: byte[]) =
    if name.Length < 2 || name.Length > maxNameBytes || name.Length % 2 <> 0 then false
    else
        let mutable ok = true
        let mutable dots = true
        let mutable i = 0
        while i < name.Length do
            let code = int name.[i] ||| (int name.[i + 1] <<< 8)
            if code = 0 || code = 47 || code = 92 then ok <- false
            if code <> 46 then dots <- false
            i <- i + 2
        ok && not (dots && name.Length <= 4)

// Printable ASCII except both slashes.
let private validChar c = c >= 32 && c < 127 && c <> 47 && c <> 92

let private validName (name: string) =
    if name.Length = 0 || name.Length > VfsScope.maxSegmentLen || name = "." || name = ".." then false
    else
        let mutable ok = true
        for i = 0 to name.Length - 1 do
            if not (validChar (int name.[i])) then ok <- false
        ok

let private validPath (path: string[]) =
    let mutable ok = true
    for i = 0 to path.Length - 1 do
        if not (validName path.[i]) then ok <- false
    ok

let private widen (name: string) : byte[] =
    let wide = Array.zeroCreate<byte> (2 * name.Length)
    for i = 0 to name.Length - 1 do wide.[2 * i] <- byte (int name.[i])
    wide

// The ASCII bytes of a name which a path can express. Callers check stored
// bytes here before building a string, which natively has 8-bit characters.
let private narrow (wide: byte[]) : byte[] option =
    let mutable ok = validWide wide
    let mutable i = 0
    while ok && i < wide.Length do
        ok <- validChar (int wide.[i]) && wide.[i + 1] = 0uy
        i <- i + 2
    if ok then Some (Array.init (wide.Length / 2) (fun i -> wide.[2 * i])) else None

// No fold means that names are compared exactly.
let private foldName (fold: (byte[] -> byte[]) option) (name: byte[]) : Result<byte[], VfsScope.ScopeError> =
    if not (validWide name) then Error VfsScope.InvalidPath
    else
        match fold with
        | None -> Ok name
        | Some f ->
            let folded = f name
            if folded.Length < 2 || folded.Length > maxNameBytes || folded.Length % 2 <> 0 then Error VfsScope.InvalidPath
            else Ok folded

// A stored name must still fold to its key, or the caller changed its policy.
let private foldsTo (fold: (byte[] -> byte[]) option) (folded: byte[]) (name: byte[]) =
    match foldName fold name with
    | Ok again -> equal again folded
    | Error _ -> false

// ---------------------------------------------------------------------------
// Encoding
// ---------------------------------------------------------------------------

let private putInt64 (b: byte[]) at (n: int64) =
    for i = 0 to 7 do b.[at + i] <- byte ((n >>> (56 - 8 * i)) &&& 255L)

let private getInt64 (b: byte[]) at =
    let mutable n = 0L
    for i = 0 to 7 do n <- (n <<< 8) ||| int64 b.[at + i]
    n

let private nameKey (kind: byte) (id: int64) (name: byte[]) : byte[] =
    let key = Array.zeroCreate<byte> (9 + name.Length)
    key.[0] <- kind
    putInt64 key 1 id
    Array.blit name 0 key 9 name.Length
    key

let private idKey (kind: byte) (id: int64) : byte[] = nameKey kind id [||]

let private extentKey (stream: int64) (number: int64) : byte[] =
    let key = Array.zeroCreate<byte> 17
    key.[0] <- 2uy
    putInt64 key 1 stream
    putInt64 key 9 number
    key

let private metaKey (id: int64) (tag: int) : byte[] =
    let key = Array.zeroCreate<byte> 13
    key.[0] <- 7uy
    putInt64 key 1 id
    for i = 0 to 3 do key.[9 + i] <- byte ((tag >>> (24 - 8 * i)) &&& 255)
    key

// Id maxInt64 is never issued, so id + 1 always bounds a key range.
let private validId (id: int64) = id >= rootId && id < maxInt64

let private encodeNode (node: Node) : byte[] =
    let b = Array.zeroCreate<byte> 25
    b.[0] <- (if node.Dir then 1uy else 0uy)
    putInt64 b 1 (int64 node.Names)
    putInt64 b 9 node.Parent
    putInt64 b 17 node.Size
    b

let private decodeNode (id: int64) (b: byte[]) : Node option =
    if b.Length <> 25 || b.[0] > 1uy then None
    else
        let dir = (b.[0] = 1uy)
        let names = getInt64 b 1
        let parent = getInt64 b 9
        let size = getInt64 b 17
        let sound =
            if dir then size = 0L && ((names = 0L && parent = 0L) || (names = 1L && validId parent))
            else size >= 0L && names >= 0L && names <= 0x7fffffffL && parent = 0L
        if sound then Some { Inode = id; Dir = dir; Names = int names; Parent = parent; Size = size } else None

let private packable (name: byte[]) =
    let mutable i = 1
    while i < name.Length && name.[i] = 0uy do i <- i + 2
    i >= name.Length

let private pack (name: byte[]) : byte[] =
    if packable name then Array.init (name.Length / 2) (fun i -> name.[2 * i]) else name

// The name which ends a value. The caller still has to validate it.
let private unpack (b: byte[]) (at: int) (packed: bool) : byte[] =
    if not packed then Array.sub b at (b.Length - at)
    else
        let name = Array.zeroCreate<byte> (2 * (b.Length - at))
        for i = at to b.Length - 1 do name.[2 * (i - at)] <- b.[i]
        name

let private flags (first: bool) (name: byte[]) : byte =
    byte ((if first then 1 else 0) + (if packable name then 2 else 0))

let private encodeLink (target: int64) (dir: bool) (name: byte[]) : byte[] =
    nameKey (flags dir name) target (pack name)

let private decodeLink (b: byte[]) : Link option =
    if b.Length < 9 || b.[0] > 3uy then None
    else
        let target = getInt64 b 1
        let name = unpack b 9 (b.[0] >= 2uy)
        if target = rootId || not (validId target) || not (validWide name) then None
        else Some { Target = target; IsDir = ((int b.[0] &&& 1) = 1); Label = name; Known = None }

let private encodeFork (fork: Fork) : byte[] =
    let name = pack fork.Title
    let b = Array.zeroCreate<byte> (17 + name.Length)
    putInt64 b 0 fork.Owner
    b.[8] <- flags fork.Attached fork.Title
    putInt64 b 9 fork.Extent
    Array.blit name 0 b 17 name.Length
    b

let private decodeFork (id: int64) (b: byte[]) : Fork option =
    if b.Length < 17 || b.[8] > 3uy then None
    else
        let owner = getInt64 b 0
        let size = getInt64 b 9
        let name = unpack b 17 (b.[8] >= 2uy)
        if not (validId owner) || size < 0L || not (validWide name) then None
        else Some { Number = id; Owner = owner; Attached = ((int b.[8] &&& 1) = 1); Extent = size; Title = name }

// A version 1 entry is link and node at once.
let private decodeOld (key: byte[]) (b: byte[]) : Link option =
    if key.Length < 10 || b.Length <> 17 || b.[0] > 1uy then None
    else
        let parent = getInt64 key 1
        let id = getInt64 b 1
        let size = getInt64 b 9
        let dir = (b.[0] = 1uy)
        let name = Array.zeroCreate<byte> (2 * (key.Length - 9))
        for i = 9 to key.Length - 1 do name.[2 * (i - 9)] <- key.[i]
        if (narrow name).IsNone || not (validId parent) || id = rootId || not (validId id) || size < 0L ||
           (dir && size <> 0L) then None
        else
            let node = { Inode = id; Dir = dir; Names = 1; Parent = (if dir then parent else 0L); Size = size }
            Some { Target = id; IsDir = dir; Label = name; Known = Some node }

let private encodeSuper (version: int) (next: int64) : byte[] =
    let b = Array.zeroCreate<byte> 16
    Array.blit signature 0 b 0 signature.Length
    b.[7] <- byte version
    putInt64 b 8 next
    b

// The version and the next id. Unknown versions are refused.
let private decodeSuper (b: byte[]) : (int * int64) option =
    if b.Length <> 16 then None
    else
        let mutable i = 0
        while i < signature.Length && b.[i] = signature.[i] do i <- i + 1
        let version = int b.[7]
        let next = getInt64 b 8
        if i = signature.Length && (version = 1 || version = 2) && next > rootId then Some (version, next) else None

// ---------------------------------------------------------------------------
// Transactions
// ---------------------------------------------------------------------------

let private isLive (volume: Volume) =
    let bound =
        match volume.Token with
        | Some token -> token.Live
        | None -> true
    volume.Open && volume.Core.Mounted && bound && volume.Core.Device.IsLive ()

let private mayWrite (volume: Volume) =
    let allowed =
        match volume.Token with
        | Some token -> token.Writable
        | None -> true
    allowed && volume.Core.Device.Writable

let private stateOf (volume: Volume) : RootState =
    match volume.Token with
    | Some token -> token.State
    | None -> volume.Core.Primary

let private start (volume: Volume) write : Result<BlockTree.Transaction, VfsScope.ScopeError> =
    let db = volume.Core.Db
    if not (isLive volume) then Error VfsScope.Revoked
    else
        match volume.Token with
        | None -> tree (if write then BlockTree.beginWrite db else BlockTree.beginRead db)
        | Some token when write && not token.Writable -> Error VfsScope.Denied
        | Some token ->
            tree (if write then BlockTree.beginWriteRoot db token.Root else BlockTree.beginReadRoot db token.Root)

// Every normal path closes the transaction exactly once; commit always does.
// Finishing without a commit discards every edit. A write body which made no
// edits commits without publishing a new root.
let private complete (tx: BlockTree.Transaction) write (body: BlockTree.Transaction -> Result<'a, VfsScope.ScopeError>)
    : Result<'a, VfsScope.ScopeError> =
    match body tx with
    | Error e ->
        BlockTree.finish tx
        Error e
    | Ok value ->
        // The device may have been revoked during the last read of the body.
        let closed =
            if write then BlockTree.commit tx
            else
                let live = BlockTree.checkTransaction tx false
                BlockTree.finish tx
                live
        match tree closed with
        | Error e -> Error e
        | Ok () -> Ok value

let private conclude (tx: BlockTree.Transaction) write (body: BlockTree.Transaction -> Result<'a, VfsScope.ScopeError>)
    : Result<'a, VfsScope.ScopeError> =
#if RBT
    complete tx write body
#else
    // A hosted device can throw anywhere. Finishing twice is harmless.
    try complete tx write body
    with _ ->
        BlockTree.finish tx
        reraise ()
#endif

let private transact (volume: Volume) write (body: BlockTree.Transaction -> Result<'a, VfsScope.ScopeError>)
    : Result<'a, VfsScope.ScopeError> =
    match start volume write with
    | Error e -> Error e
    | Ok tx -> conclude tx write body

let private readSuper (store: BlockTree.Transaction) : Result<int * int64, VfsScope.ScopeError> =
    match tree (BlockTree.get store superKey) with
    | Error e -> Error e
    | Ok None -> Error VfsScope.BackendError
    | Ok (Some raw) ->
        match decodeSuper raw with
        | Some super -> Ok super
        | None -> Error VfsScope.BackendError

// Nothing has been edited yet, so the version read here is a committed one.
let private readVersion (state: RootState) (store: BlockTree.Transaction) : Result<int, VfsScope.ScopeError> =
    if state.Upgraded then Ok 2
    else
        match readSuper store with
        | Error e -> Error e
        | Ok (version, _) ->
            if version = 2 then state.Upgraded <- true
            Ok version

let private noBytes : byte[] = [||]

let private findWatch (watches: ResizeArray<Watch>) (subject: int64) (spelling: byte[]) =
    let mutable i = 0
    while i < watches.Count && not (watches.[i].Subject = subject && equal watches.[i].Spelling spelling) do i <- i + 1
    if i < watches.Count then i else -1

// Only for what is committed: call it outside write transactions.
let private observe (state: RootState) (watches: ResizeArray<Watch>) (subject: int64) (within: int64) (spelling: byte[]) : Watch =
    let i = findWatch watches subject spelling
    if i >= 0 then watches.[i]
    else
        state.LastSerial <- state.LastSerial + 1L
        let watch = { Serial = state.LastSerial; Subject = subject; Within = within; Spelling = spelling; Current = true }
        watches.Add watch
        watch

let private touch (tx: Tx) (watch: Watch) : unit =
    let changed =
        match tx.Changed with
        | Some list -> list
        | None ->
            let list = ResizeArray<Watch>()
            tx.Changed <- Some list
            list
    let mutable i = 0
    while i < changed.Count && changed.[i].Serial <> watch.Serial do i <- i + 1
    if i = changed.Count then changed.Add watch

// Every edit of the data of a stream comes here, even one which leaves the same
// bytes, and so does its removal from its object.
let private touchStream (tx: Tx) (id: int64) : unit =
    let i = findWatch tx.Shared.Streams id noBytes
    if i >= 0 then touch tx tx.Shared.Streams.[i]

// All streams of an object which loses its last name.
let private touchOwned (tx: Tx) (owner: int64) : unit =
    let watches = tx.Shared.Streams
    for i = 0 to watches.Count - 1 do
        if watches.[i].Within = owner then touch tx watches.[i]

let private touchSlot (tx: Tx) (parent: int64) (folded: byte[]) : unit =
    let i = findWatch tx.Shared.Slots parent folded
    if i >= 0 then touch tx tx.Shared.Slots.[i]

let private endWatches (tx: Tx) : unit =
    match tx.Changed with
    | None -> ()
    | Some changed ->
        for i = 0 to changed.Count - 1 do
            let watch = changed.[i]
            watch.Current <- false
            let watches = if watch.Spelling.Length = 0 then tx.Shared.Streams else tx.Shared.Slots
            let at = findWatch watches watch.Subject watch.Spelling
            if at >= 0 then watches.RemoveAt at

let private run (volume: Volume) write (body: Tx -> Result<'a, VfsScope.ScopeError>) : Result<'a, VfsScope.ScopeError> =
    let state = stateOf volume
    match start volume write with
    | Error e -> Error e
    | Ok opened ->
        // The body only ever sees the version which is read first.
        let tx = { Store = opened; Shared = state; Version = 1; Broken = None; Changed = None }
        let result =
            conclude opened write (fun store ->
                match readVersion state store with
                | Error e -> Error e
                | Ok version ->
                    tx.Version <- version
                    match body tx with
                    | Error e -> Error e
                    | Ok value ->
                        match tx.Broken with
                        | Some e -> Error e
                        | None -> Ok value)
        match result with
        | Ok _ when write -> endWatches tx
        | _ -> ()
        result

// Ask the owner of the root. Its policy covers paths and documents, never the
// operations by id, which are its own.
let private allow (tx: Tx) (owner: int64) (stream: int64) (access: Access) : Result<unit, VfsScope.ScopeError> =
    match tx.Shared.Policy with
    | Some permits when not (permits owner stream access) -> Error VfsScope.Denied
    | _ -> Ok ()

// Operations refuse whatever they can before their first edit. The edits go
// through settle, so a failure among them spoils the whole transaction.
let private settle (tx: Tx) (result: Result<'a, VfsScope.ScopeError>) : Result<'a, VfsScope.ScopeError> =
    match result with
    | Ok _ -> ()
    | Error e -> if tx.Broken.IsNone then tx.Broken <- Some e
    result

let private getKey (tx: Tx) (key: byte[]) : Result<byte[] option, VfsScope.ScopeError> = tree (BlockTree.get tx.Store key)
let private putKey (tx: Tx) (key: byte[]) (value: byte[]) : Result<unit, VfsScope.ScopeError> = tree (BlockTree.put tx.Store key value)
let private removeKey (tx: Tx) (key: byte[]) : Result<unit, VfsScope.ScopeError> = tree (BlockTree.remove tx.Store key)

// Visit a range. The visitor returns false for a malformed record.
let private visitRange (tx: Tx) (lower: byte[]) (upper: byte[]) (visit: byte[] -> byte[] -> bool)
    : Result<unit, VfsScope.ScopeError> =
    let mutable valid = true
    let result =
        BlockTree.scan tx.Store lower (Some upper) (fun key value ->
            valid <- visit key value
            valid)
    match tree result with
    | Error e -> Error e
    | Ok () -> if valid then Ok () else Error VfsScope.BackendError

let private newId (tx: Tx) : Result<int64, VfsScope.ScopeError> =
    match readSuper tx.Store with
    | Error e -> Error e
    | Ok (_, next) when next = maxInt64 -> Error VfsScope.EntryLimitExceeded
    | Ok (version, next) ->
        match putKey tx superKey (encodeSuper version (next + 1L)) with
        | Error e -> Error e
        | Ok () -> Ok next

// ---------------------------------------------------------------------------
// Objects and links
// ---------------------------------------------------------------------------

// The root has no record of its own.
let private rootNode : Node = { Inode = rootId; Dir = true; Names = 1; Parent = rootId; Size = 0L }

let private findNode (tx: Tx) (id: int64) : Result<Node option, VfsScope.ScopeError> =
    if id = rootId then Ok (Some rootNode)
    elif not (validId id) then Ok None
    elif tx.Version = 1 then
        // Version 1 has no index by id: scan every entry.
        let mutable found : Node option = None
        let result =
            visitRange tx [| 1uy |] [| 2uy |] (fun key raw ->
                match decodeOld key raw with
                | None -> false
                | Some link ->
                    if link.Target = id then found <- link.Known
                    true)
        match result with
        | Error e -> Error e
        | Ok () -> Ok found
    else
        match getKey tx (idKey 3uy id) with
        | Error e -> Error e
        | Ok None -> Ok None
        | Ok (Some raw) ->
            match decodeNode id raw with
            | Some node -> Ok (Some node)
            | None -> Error VfsScope.BackendError

let private loadNode (tx: Tx) (id: int64) : Result<Node, VfsScope.ScopeError> =
    match findNode tx id with
    | Error e -> Error e
    | Ok None -> Error VfsScope.NotFound
    | Ok (Some node) -> Ok node

// The node behind an entry must exist and agree with it.
let private follow (tx: Tx) (link: Link) : Result<Node, VfsScope.ScopeError> =
    match link.Known with
    | Some node -> Ok node
    | None ->
        match findNode tx link.Target with
        | Error e -> Error e
        | Ok (Some node) when node.Dir = link.IsDir && node.Names > 0 -> Ok node
        | Ok _ -> Error VfsScope.BackendError

let private putNode (tx: Tx) (node: Node) : Result<unit, VfsScope.ScopeError> = putKey tx (idKey 3uy node.Inode) (encodeNode node)

let private withNames (node: Node) (names: int) : Node =
    { Inode = node.Inode; Dir = node.Dir; Names = names; Parent = (if names = 0 then 0L else node.Parent); Size = node.Size }

let private withSize (node: Node) (size: int64) : Node =
    { Inode = node.Inode; Dir = node.Dir; Names = node.Names; Parent = node.Parent; Size = size }

// A directory which can hold entries. A detached one cannot.
let private requireDir (tx: Tx) (id: int64) : Result<unit, VfsScope.ScopeError> =
    match loadNode tx id with
    | Error e -> Error e
    | Ok node when not node.Dir -> Error VfsScope.NotDirectory
    | Ok node when node.Names = 0 -> Error VfsScope.NotFound
    | Ok _ -> Ok ()

let private entryKind (tx: Tx) = if tx.Version = 1 then 1uy else 4uy

// The entries of a directory in key order.
let private readLinks (tx: Tx) (parent: int64) : Result<ResizeArray<Link>, VfsScope.ScopeError> =
    let kind = entryKind tx
    let links = ResizeArray<Link>()
    let result =
        visitRange tx (idKey kind parent) (idKey kind (parent + 1L)) (fun key raw ->
            match (if kind = 1uy then decodeOld key raw else decodeLink raw) with
            | None -> false
            | Some link ->
                links.Add link
                true)
    match result with
    | Error e -> Error e
    | Ok () -> Ok links

let private requireEmpty (tx: Tx) (id: int64) : Result<unit, VfsScope.ScopeError> =
    let kind = entryKind tx
    let mutable empty = true
    let result =
        BlockTree.scan tx.Store (idKey kind id) (Some (idKey kind (id + 1L))) (fun _ _ ->
            empty <- false
            false)
    match tree result with
    | Error e -> Error e
    | Ok () -> if empty then Ok () else Error VfsScope.NotEmpty

// Version 1 keys are exact, so there any other spelling takes a scan.
let private findOld (tx: Tx) (parent: int64) (name: byte[]) (fold: (byte[] -> byte[]) option) (folded: byte[])
    : Result<Link option, VfsScope.ScopeError> =
    let direct =
        match narrow name with
        | None -> Ok None
        | Some ascii ->
            let key = nameKey 1uy parent ascii
            match getKey tx key with
            | Error e -> Error e
            | Ok None -> Ok None
            | Ok (Some raw) ->
                match decodeOld key raw with
                | Some link -> Ok (Some link)
                | None -> Error VfsScope.BackendError
    match direct with
    | Error e -> Error e
    | Ok (Some link) -> Ok (Some link)
    | Ok None when fold.IsNone -> Ok None
    | Ok None ->
        match readLinks tx parent with
        | Error e -> Error e
        | Ok links ->
            let mutable found : Link option = None
            for i = 0 to links.Count - 1 do
                if found.IsNone && foldsTo fold folded links.[i].Label then found <- Some links.[i]
            Ok found

// Find a name in a directory which the caller has checked.
let private findSlot (tx: Tx) (parent: int64) (name: byte[]) (fold: (byte[] -> byte[]) option) : Result<Slot, VfsScope.ScopeError> =
    match foldName fold name with
    | Error e -> Error e
    | Ok folded ->
        let found =
            if tx.Version = 1 then findOld tx parent name fold folded
            else
                match getKey tx (nameKey 4uy parent folded) with
                | Error e -> Error e
                | Ok None -> Ok None
                | Ok (Some raw) ->
                    match decodeLink raw with
                    | Some link when foldsTo fold folded link.Label -> Ok (Some link)
                    | _ -> Error VfsScope.BackendError
        match found with
        | Error e -> Error e
        | Ok link -> Ok { Folded = folded; Found = link }

let private putLink (tx: Tx) (parent: int64) (folded: byte[]) (target: int64) (dir: bool) (name: byte[])
    : Result<unit, VfsScope.ScopeError> =
    putKey tx (nameKey 4uy parent folded) (encodeLink target dir name)

// Edits of an entry, as opposed to its mere conversion by an upgrade.
let private enter (tx: Tx) (parent: int64) (folded: byte[]) (target: int64) (dir: bool) (name: byte[])
    : Result<unit, VfsScope.ScopeError> =
    touchSlot tx parent folded
    putLink tx parent folded target dir name

let private vacate (tx: Tx) (parent: int64) (folded: byte[]) : Result<unit, VfsScope.ScopeError> =
    touchSlot tx parent folded
    removeKey tx (nameKey 4uy parent folded)

// ---------------------------------------------------------------------------
// Upgrade
// ---------------------------------------------------------------------------

// Two entries for one id, or an id yet to be issued, would later collide.
let private convertEntry (tx: Tx) (next: int64) (key: byte[]) (link: Link) : Result<unit, VfsScope.ScopeError> =
    match link.Known with
    | None -> Error VfsScope.BackendError
    | Some _ when link.Target >= next -> Error VfsScope.BackendError
    | Some node ->
        match getKey tx (idKey 3uy link.Target) with
        | Error e -> Error e
        | Ok (Some _) -> Error VfsScope.BackendError
        | Ok None ->
            putNode tx node
            |> andThen (fun () -> putLink tx (getInt64 key 1) link.Label link.Target link.IsDir link.Label)
            |> andThen (fun () -> removeKey tx key)

// A scan callback cannot edit, so convert a bounded batch after each scan.
// Converted entries leave the range.
let private upgrade (tx: Tx) : Result<unit, VfsScope.ScopeError> =
    match readSuper tx.Store with
    | Error e -> Error e
    | Ok (_, next) ->
        let mutable problem : VfsScope.ScopeError option = None
        let mutable more = true
        while more && problem.IsNone do
            let keys = ResizeArray<byte[]>()
            let links = ResizeArray<Link>()
            let mutable valid = true
            let result =
                BlockTree.scan tx.Store [| 1uy |] (Some [| 2uy |]) (fun key raw ->
                    match decodeOld key raw with
                    | Some link ->
                        keys.Add key
                        links.Add link
                    | None -> valid <- false
                    valid && keys.Count < 64)
            more <- (keys.Count = 64)
            match tree result with
            | Error e -> problem <- Some e
            | Ok () when not valid -> problem <- Some VfsScope.BackendError
            | Ok () ->
                let mutable i = 0
                while i < keys.Count && problem.IsNone do
                    match convertEntry tx next keys.[i] links.[i] with
                    | Error e -> problem <- Some e
                    | Ok () -> i <- i + 1
        match problem with
        | Some e -> Error e
        | None ->
            match putKey tx superKey (encodeSuper 2 next) with
            | Error e -> Error e
            | Ok () ->
                tx.Version <- 2
                Ok ()

// Every edit starts here: check the right to write, then move to version 2.
let private prepare (tx: Tx) : Result<unit, VfsScope.ScopeError> =
    match tree (BlockTree.checkTransaction tx.Store true) with
    | Error e -> Error e
    | Ok () ->
        match tx.Broken with
        | Some e -> Error e
        | None -> if tx.Version = 1 then settle tx (upgrade tx) else Ok ()

// ---------------------------------------------------------------------------
// Extents
// ---------------------------------------------------------------------------

let private validExtent (data: byte[]) = data.Length > 0 && data.Length <= extentSize

// Fill a zeroed buffer from a range which lies within the stream. The scan
// visits only extents that exist.
let private readExtents (tx: Tx) (id: int64) (offset: int64) (dst: byte[]) : Result<unit, VfsScope.ScopeError> =
    if dst.Length = 0 then Ok ()
    else
        let width = int64 extentSize
        let first = offset / width
        let last = (offset + int64 (dst.Length - 1)) / width
        visitRange tx (extentKey id first) (extentKey id (last + 1L)) (fun key data ->
            if key.Length <> 17 || not (validExtent data) then false
            else
                // Work relative to the offset: the end of the last
                // representable extent does not fit in an int64.
                let delta = getInt64 key 9 * width - offset
                let src = if delta < 0L then int (0L - delta) else 0
                let pos = if delta > 0L then int delta else 0
                let n = min (data.Length - src) (dst.Length - pos)
                if n > 0 then Array.blit data src dst pos n
                true)

// Read a range which lies within the stream, if one array can hold it.
let private readBytes (tx: Tx) (id: int64) (offset: int64) (count: int64) : Result<byte[], VfsScope.ScopeError> =
    if count > maxArray then Error VfsScope.BackendError
    else
        let data = Array.zeroCreate<byte> (int count)
        match readExtents tx id offset data with
        | Error e -> Error e
        | Ok () -> Ok data

// BlockTree.put copies its argument and BlockTree.get returns an array we own,
// so data, old extents and one scratch buffer can all be passed to put.
let private writeExtents (tx: Tx) (id: int64) (offset: int64) (data: byte[]) : Result<unit, VfsScope.ScopeError> =
    let width = int64 extentSize
    let mutable problem : VfsScope.ScopeError option = None
    let mutable scratch : byte[] = [||]
    let mutable pos = 0
    while pos < data.Length && problem.IsNone do
        let at = offset + int64 pos
        let skip = int (at % width)
        let n = min (extentSize - skip) (data.Length - pos)
        let key = extentKey id (at / width)
        // Only a partial write needs the bytes around it.
        let previous = if n = extentSize then Ok None else getKey tx key
        match previous with
        | Error e -> problem <- Some e
        | Ok (Some old) when not (validExtent old) -> problem <- Some VfsScope.BackendError
        | Ok found ->
            let old = match found with Some bytes -> bytes | None -> [||]
            let next =
                // All of data is exactly the new extent.
                if skip = 0 && n = data.Length && old.Length <= n then data
                else
                    let target =
                        if old.Length >= skip + n then old
                        elif n = extentSize then
                            if scratch.Length = 0 then scratch <- Array.zeroCreate<byte> extentSize
                            scratch
                        else
                            let grown = Array.zeroCreate<byte> (skip + n)
                            Array.blit old 0 grown 0 old.Length
                            grown
                    Array.blit data pos target skip n
                    target
            match putKey tx key next with
            | Error e -> problem <- Some e
            | Ok () -> pos <- pos + n
    outcome problem

// A scan callback cannot edit, so remove a bounded batch after each scan.
let private removeRange (tx: Tx) (lower: byte[]) (upper: byte[]) : Result<unit, VfsScope.ScopeError> =
    let batch = Array.create 64 lower
    let mutable problem : VfsScope.ScopeError option = None
    let mutable count = batch.Length
    while count = batch.Length && problem.IsNone do
        count <- 0
        let result =
            BlockTree.scanLengths tx.Store lower (Some upper) (fun key _ ->
                batch.[count] <- key
                count <- count + 1
                count < batch.Length)
        match tree result with
        | Error e -> problem <- Some e
        | Ok () ->
            let mutable i = 0
            while i < count && problem.IsNone do
                match removeKey tx batch.[i] with
                | Error e -> problem <- Some e
                | Ok () -> i <- i + 1
    outcome problem

// Remove all stored bytes at or beyond size, including the end of a partial
// extent, so that growing the stream again exposes only zeros.
let private discardFrom (tx: Tx) (id: int64) (size: int64) : Result<unit, VfsScope.ScopeError> =
    let width = int64 extentSize
    let number = size / width
    let keep = int (size % width)
    let trimmed =
        if keep = 0 then Ok ()
        else
            let key = extentKey id number
            match getKey tx key with
            | Error e -> Error e
            | Ok (Some old) when not (validExtent old) -> Error VfsScope.BackendError
            | Ok (Some old) when old.Length > keep -> putKey tx key (Array.sub old 0 keep)
            | Ok _ -> Ok ()
    match trimmed with
    | Error e -> Error e
    | Ok () ->
        let first = if keep = 0 then number else number + 1L
        removeRange tx (extentKey id first) (extentKey (id + 1L) 0L)

// Visit the numbers of the stored extents in [first, last), without reading
// their data, until the visitor returns false. Gaps cost nothing.
let private visitExtents (tx: Tx) (id: int64) (first: int64) (last: int64) (visit: int64 -> bool)
    : Result<unit, VfsScope.ScopeError> =
    let mutable valid = true
    let result =
        BlockTree.scanLengths tx.Store (extentKey id first) (Some (extentKey id last)) (fun key length ->
            valid <- key.Length = 17 && length > 0 && length <= extentSize
            valid && visit (getInt64 key 9))
    match tree result with
    | Error e -> Error e
    | Ok () -> if valid then Ok () else Error VfsScope.BackendError

// Zero the bytes [from, until) of one extent. Zeros at its end need not be
// stored, and an extent of nothing else is removed.
let private zeroExtent (tx: Tx) (id: int64) (number: int64) (from: int) (until: int) : Result<unit, VfsScope.ScopeError> =
    let key = extentKey id number
    match getKey tx key with
    | Error e -> Error e
    | Ok None -> Ok ()
    | Ok (Some old) when not (validExtent old) -> Error VfsScope.BackendError
    | Ok (Some old) ->
        let mutable changed = false
        for i = from to (min until old.Length) - 1 do
            if old.[i] <> 0uy then
                old.[i] <- 0uy
                changed <- true
        let mutable keep = old.Length
        while keep > 0 && old.[keep - 1] = 0uy do keep <- keep - 1
        if keep = 0 then removeKey tx key
        elif keep < old.Length then putKey tx key (Array.sub old 0 keep)
        elif changed then putKey tx key old
        else Ok ()

// Zero the bytes [offset, finish), which must be within the stream and not empty.
let private zeroExtents (tx: Tx) (id: int64) (offset: int64) (finish: int64) : Result<unit, VfsScope.ScopeError> =
    let width = int64 extentSize
    let head = offset / width
    let tail = finish / width
    let from = int (offset % width)
    let until = int (finish % width)
    if head = tail then zeroExtent tx id head from until
    else
        (if from = 0 then Ok () else zeroExtent tx id head from extentSize)
        |> andThen (fun () ->
            let first = if from = 0 then head else head + 1L
            removeRange tx (extentKey id first) (extentKey id tail))
        |> andThen (fun () -> if until = 0 then Ok () else zeroExtent tx id tail 0 until)

// ---------------------------------------------------------------------------
// Streams
// ---------------------------------------------------------------------------

let private findFork (tx: Tx) (id: int64) : Result<Fork option, VfsScope.ScopeError> =
    if tx.Version = 1 || not (validId id) then Ok None
    else
        match getKey tx (idKey 5uy id) with
        | Error e -> Error e
        | Ok None -> Ok None
        | Ok (Some raw) ->
            match decodeFork id raw with
            | Some fork -> Ok (Some fork)
            | None -> Error VfsScope.BackendError

let private putFork (tx: Tx) (fork: Fork) : Result<unit, VfsScope.ScopeError> = putKey tx (idKey 5uy fork.Number) (encodeFork fork)

// The stream behind a record in the index of its object.
let private indexedFork (tx: Tx) (owner: int64) (raw: byte[]) : Result<Fork, VfsScope.ScopeError> =
    if raw.Length <> 8 then Error VfsScope.BackendError
    else
        match findFork tx (getInt64 raw 0) with
        | Error e -> Error e
        | Ok (Some fork) when fork.Attached && fork.Owner = owner -> Ok fork
        | Ok _ -> Error VfsScope.BackendError

// The named streams of an object in key order.
let private readForks (tx: Tx) (owner: int64) : Result<ResizeArray<Fork>, VfsScope.ScopeError> =
    let forks = ResizeArray<Fork>()
    if tx.Version = 1 then Ok forks
    else
        let index = ResizeArray<byte[]>()
        visitRange tx (idKey 6uy owner) (idKey 6uy (owner + 1L)) (fun _ raw ->
            index.Add raw
            true)
        |> andThen (fun () ->
            each index (fun raw ->
                match indexedFork tx owner raw with
                | Error e -> Error e
                | Ok fork ->
                    forks.Add fork
                    Ok ()))
        |> andThen (fun () -> Ok forks)

let private findForkSlot (tx: Tx) (owner: int64) (name: byte[]) (fold: (byte[] -> byte[]) option)
    : Result<ForkSlot, VfsScope.ScopeError> =
    match foldName fold name with
    | Error e -> Error e
    | Ok folded ->
        let key = nameKey 6uy owner folded
        match getKey tx key with
        | Error e -> Error e
        | Ok None -> Ok { ForkKey = key; Stream = None }
        | Ok (Some raw) ->
            match indexedFork tx owner raw with
            | Error e -> Error e
            | Ok fork when not (foldsTo fold folded fork.Title) -> Error VfsScope.BackendError
            | Ok fork -> Ok { ForkKey = key; Stream = Some fork }

let private loadData (tx: Tx) (id: int64) : Result<Data, VfsScope.ScopeError> =
    match findNode tx id with
    | Error e -> Error e
    | Ok (Some node) when node.Dir -> Error VfsScope.IsDirectory
    | Ok (Some node) -> Ok (Default node)
    | Ok None ->
        match findFork tx id with
        | Error e -> Error e
        | Ok (Some fork) -> Ok (Named fork)
        | Ok None -> Error VfsScope.NotFound

let private dataSize (data: Data) : int64 =
    match data with
    | Default node -> node.Size
    | Named fork -> fork.Extent

let private putSize (tx: Tx) (data: Data) (size: int64) : Result<unit, VfsScope.ScopeError> =
    match data with
    | Default node -> putNode tx (withSize node size)
    | Named fork ->
        putFork tx { Number = fork.Number; Owner = fork.Owner; Attached = fork.Attached; Extent = size; Title = fork.Title }

// ---------------------------------------------------------------------------
// References and orphans
// ---------------------------------------------------------------------------

let private findRef (state: RootState) (id: int64) =
    let mutable i = 0
    while i < state.Refs.Count && state.Refs.[i].Held <> id do i <- i + 1
    if i < state.Refs.Count then i else -1

let private isHeld (tx: Tx) (id: int64) = findRef tx.Shared id >= 0

let private destroyFork (tx: Tx) (id: int64) : Result<unit, VfsScope.ScopeError> =
    discardFrom tx id 0L
    |> andThen (fun () -> removeKey tx (idKey 5uy id))

// Free a stream which its object no longer lists, or leave it to its holders.
let private dropFork (tx: Tx) (fork: Fork) : Result<unit, VfsScope.ScopeError> =
    touchStream tx fork.Number
    if isHeld tx fork.Number then
        putFork tx { Number = fork.Number; Owner = fork.Owner; Attached = false; Extent = fork.Extent; Title = fork.Title }
        |> andThen (fun () -> putKey tx (idKey 8uy fork.Number) [| 1uy |])
    else destroyFork tx fork.Number

// Free an object without links. A retained stream outlives it on its own.
let private destroyNode (tx: Tx) (node: Node) : Result<unit, VfsScope.ScopeError> =
    let id = node.Inode
    readForks tx id
    |> andThen (fun forks -> each forks (fun fork -> dropFork tx fork))
    |> andThen (fun () -> removeRange tx (idKey 6uy id) (idKey 6uy (id + 1L)))
    |> andThen (fun () -> removeRange tx (idKey 7uy id) (idKey 7uy (id + 1L)))
    |> andThen (fun () -> if node.Dir then Ok () else discardFrom tx id 0L)
    |> andThen (fun () -> removeKey tx (idKey 3uy id))

// Account for one removed link. The caller edits the entry itself, and has
// checked that a directory is empty.
let private dropName (tx: Tx) (node: Node) : Result<unit, VfsScope.ScopeError> =
    if node.Names > 1 then putNode tx (withNames node (node.Names - 1))
    else
        touchOwned tx node.Inode
        if isHeld tx node.Inode then
            putNode tx (withNames node 0)
            |> andThen (fun () -> putKey tx (idKey 8uy node.Inode) [| 0uy |])
        else destroyNode tx node

// Free one orphan, unless it is retained. Never free what still has a name.
let private reapOne (tx: Tx) (id: int64) (marker: byte[]) : Result<unit, VfsScope.ScopeError> =
    if isHeld tx id then Ok ()
    elif marker.Length <> 1 || id = rootId || not (validId id) then Error VfsScope.BackendError
    else
        let freed =
            if marker.[0] = 0uy then
                match findNode tx id with
                | Error e -> Error e
                | Ok (Some node) when node.Names = 0 -> destroyNode tx node
                | Ok _ -> Error VfsScope.BackendError
            else
                match findFork tx id with
                | Error e -> Error e
                | Ok (Some fork) when not fork.Attached -> destroyFork tx id
                | Ok _ -> Error VfsScope.BackendError
        freed |> andThen (fun () -> removeKey tx (idKey 8uy id))

// Orphans which nobody retains.
let private readOrphans (tx: Tx) : Result<ResizeArray<int64>, VfsScope.ScopeError> =
    let orphans = ResizeArray<int64>()
    if tx.Version = 1 then Ok orphans
    else
        let result =
            visitRange tx [| 8uy |] [| 9uy |] (fun key _ ->
                if key.Length <> 9 then false
                else
                    let id = getInt64 key 1
                    if not (isHeld tx id) then orphans.Add id
                    true)
        match result with
        | Error e -> Error e
        | Ok () -> Ok orphans

let private reapMarked (tx: Tx) (id: int64) : Result<unit, VfsScope.ScopeError> =
    if tx.Version = 1 then Ok ()
    else
        match getKey tx (idKey 8uy id) with
        | Error e -> Error e
        | Ok None -> Ok ()
        | Ok (Some marker) -> settle tx (reapOne tx id marker)

// Free every orphan which nobody retains. Without any, this only reads. A full
// volume must still open, so there the orphans wait for a later opening.
let private reap (volume: Volume) : Result<unit, VfsScope.ScopeError> =
    if not (mayWrite volume) then Ok ()
    else
        match run volume false readOrphans with
        | Error e -> Error e
        | Ok orphans when orphans.Count = 0 -> Ok ()
        | Ok orphans ->
            match run volume true (fun tx -> each orphans (fun id -> reapMarked tx id)) with
            | Error VfsScope.QuotaExceeded -> Ok ()
            | result -> result

// ---------------------------------------------------------------------------
// Volumes and named roots
// ---------------------------------------------------------------------------

let private newState () : RootState =
    { Refs = ResizeArray<Ref>()
      Streams = ResizeArray<Watch>()
      Slots = ResizeArray<Watch>()
      LastSerial = 0L
      Policy = None
      Upgraded = false }

let private newGate () : Gate = { Permit = None; Begun = false }

// The device as BlockTree sees it. Its commit writes all pages, flushes, writes
// a superblock (block 0 or 1) and flushes again. Refusing the first flush leaves
// the old root in place. Refusing anything later would poison the volume over a
// change which may well be durable, so from the superblock on nothing is asked.
let private gated (gate: Gate) (device: BlockClient.Device) : BlockClient.Device =
    let permitted () =
        match gate.Permit with
        | Some permit -> permit ()
        | None -> true
    let result : BlockClient.Device =
        { Capacity = device.Capacity
          BlockSize = device.BlockSize
          Writable = device.Writable
          IsLive = device.IsLive
          Read = device.Read
          Write = (fun block data ->
            if block < 2L && gate.Permit.IsSome then
                gate.Permit <- None
                gate.Begun <- true
            device.Write block data)
          Flush = (fun () ->
            if not (permitted ()) then Error BlockClient.Revoked
            else
                match device.Flush () with
                | Ok () when not (permitted ()) -> Error BlockClient.Revoked
                | flushed -> flushed) }
    result

let private mountPrimary (device: BlockClient.Device) (gate: Gate) (db: BlockTree.Database) : Volume =
    { Core = { Db = db; Device = device; Gate = gate; Primary = newState (); Tokens = ResizeArray<Token>(); Mounted = true }
      Token = None
      Open = true }

/// Initialize blank media. If interrupted before the signature commits, the
/// media is neither blank nor a CowFs volume, and must be wiped to try again.
let format (device: BlockClient.Device) : VfsScope.ScopeResult<Volume> =
    let gate = newGate ()
    match BlockTree.format (gated gate device) with
    | Error e -> VfsScope.Err (scopeError e)
    | Ok db ->
        let volume = mountPrimary device gate db
        match transact volume true (fun tx -> tree (BlockTree.put tx superKey (encodeSuper 2 (rootId + 1L)))) with
        | Error e -> VfsScope.Err e
        | Ok () -> VfsScope.Ok volume

/// Open existing media. Never formats or upgrades; refuses anything without our
/// signature and a known version. Frees what a crash left detached.
let openVolume (device: BlockClient.Device) : VfsScope.ScopeResult<Volume> =
    let gate = newGate ()
    match BlockTree.openVolume (gated gate device) with
    | Error e -> VfsScope.Err (scopeError e)
    | Ok db ->
        let volume = mountPrimary device gate db
        match run volume false (fun _ -> Ok ()) with
        | Error e -> VfsScope.Err e
        | Ok () when not device.Writable -> VfsScope.Ok volume
        | Ok () ->
            // After an uncertain commit, a warm remount can see a root which
            // is only in the device cache. Make what we expose durable.
            match device.Flush () with
            | Error e -> VfsScope.Err (scopeError (BlockTree.Storage e))
            | Ok () ->
                match reap volume with
                | Error e -> VfsScope.Err e
                | Ok () -> VfsScope.Ok volume

let private findToken (core: Core) (name: byte[]) =
    let mutable i = 0
    while i < core.Tokens.Count && not (equal core.Tokens.[i].Root name) do i <- i + 1
    if i < core.Tokens.Count then i else -1

let private attach (core: Core) (name: byte[]) writable : Volume =
    let i = findToken core name
    let token =
        if i >= 0 then core.Tokens.[i]
        else
            let fresh = { Root = Array.copy name; Writable = writable; State = newState (); Live = true; Views = 0 }
            core.Tokens.Add fresh
            fresh
    token.Views <- token.Views + 1
    { Core = core; Token = Some token; Open = true }

/// Close a view, or the primary together with every view. The device belongs
/// to the caller and stays open. References to a root end with its last view.
let close (volume: Volume) : unit =
    if volume.Open then
        volume.Open <- false
        let core = volume.Core
        match volume.Token with
        | None ->
            core.Mounted <- false
            for i = 0 to core.Tokens.Count - 1 do core.Tokens.[i].Live <- false
            core.Tokens.Clear ()
        | Some token ->
            token.Views <- token.Views - 1
            // A dead token is no longer listed; its name may have a successor.
            if token.Live && token.Views = 0 then
                token.Live <- false
                core.Tokens.RemoveAt (findToken core token.Root)

// Finish opening a view: free the orphans which no other view retains.
let private reaped (volume: Volume) : VfsScope.ScopeResult<Volume> =
    match reap volume with
    | Ok () -> VfsScope.Ok volume
    | Error e ->
        close volume
        VfsScope.Err e

let private derive (source: Volume) (name: byte[]) writable : VfsScope.ScopeResult<Volume> =
    if not (isLive source) then VfsScope.Err VfsScope.Revoked
    elif name.Length = 0 then VfsScope.Err VfsScope.InvalidPath
    else
        let db = source.Core.Db
        let from =
            match source.Token with
            | Some token -> Some token.Root
            | None -> None
        let result =
            if writable then BlockTree.createBranch db from name
            else BlockTree.createSnapshot db from name
        match result with
        | Error BlockTree.Invalid -> VfsScope.Err VfsScope.InvalidPath
        | Error e -> VfsScope.Err (scopeError e)
        | Ok () -> reaped (attach source.Core name writable)

/// Persist an immutable named root with the current contents of source.
let snapshot (source: Volume) (name: byte[]) : VfsScope.ScopeResult<Volume> = derive source name false

/// Persist a writable named root which starts with the contents of source. It
/// inherits no references, so what source merely retains is freed in the new
/// root. Should that second step fail, the new root exists all the same.
let clone (source: Volume) (name: byte[]) : VfsScope.ScopeResult<Volume> = derive source name true

// A view carries no authority over other roots.
let private checkPrimary (volume: Volume) : Result<unit, VfsScope.ScopeError> =
    if not (isLive volume) then Error VfsScope.Revoked
    elif volume.Token.IsSome then Error VfsScope.Denied
    else Ok ()

let private readRoots (primary: Volume) : Result<(byte[] * bool)[], VfsScope.ScopeError> =
    match checkPrimary primary with
    | Error e -> Error e
    | Ok () -> tree (BlockTree.listRoots primary.Core.Db)

/// Names of all roots; true marks a writable one. The caller owns the result.
let listRoots (primary: Volume) : VfsScope.ScopeResult<(byte[] * bool)[]> = scoped (readRoots primary)

let openRoot (primary: Volume) (name: byte[]) : VfsScope.ScopeResult<Volume> =
    match readRoots primary with
    | Error e -> VfsScope.Err e
    | Ok roots ->
        let mutable found : bool option = None
        for i = 0 to roots.Length - 1 do
            let key, writable = roots.[i]
            if equal key name then found <- Some writable
        match found with
        | None -> VfsScope.Err VfsScope.NotFound
        | Some writable ->
            let volume = attach primary.Core name writable
            match run volume false (fun _ -> Ok ()) with
            | Ok () -> reaped volume
            | Error e ->
                close volume
                VfsScope.Err e

/// Persist an empty writable named root, which shares nothing with any other.
/// The name and the signature commit together, so a crash leaves all or nothing.
let createRoot (primary: Volume) (name: byte[]) : VfsScope.ScopeResult<Volume> =
    match checkPrimary primary with
    | Error e -> VfsScope.Err e
    | Ok () ->
        match BlockTree.beginCreateRoot primary.Core.Db name with
        | Error BlockTree.Invalid -> VfsScope.Err VfsScope.InvalidPath
        | Error e -> VfsScope.Err (scopeError e)
        | Ok store ->
            match conclude store true (fun tx -> tree (BlockTree.put tx superKey (encodeSuper 2 (rootId + 1L)))) with
            | Error e -> VfsScope.Err e
            | Ok () -> VfsScope.Ok (attach primary.Core name true)

/// Delete a named root and revoke all of its views.
let dropRoot (primary: Volume) (name: byte[]) : VfsScope.ScopeResult<unit> =
    match checkPrimary primary with
    | Error e -> VfsScope.Err e
    | Ok () ->
        let core = primary.Core
        match BlockTree.dropRoot core.Db name with
        | Error BlockTree.Invalid -> VfsScope.Err VfsScope.NotFound
        | Error e -> VfsScope.Err (scopeError e)
        | Ok () ->
            let i = findToken core name
            if i >= 0 then
                core.Tokens.[i].Live <- false
                core.Tokens.RemoveAt i
            VfsScope.Ok ()

// ---------------------------------------------------------------------------
// Objects by id
//
// Names are UTF-16LE. Entries are indexed by their folded name, so everyone who
// uses a root must pass the same fold, for streams too. Paths do not fold.
// ---------------------------------------------------------------------------

/// Run a compound operation as one transaction. An error from the callback, or
/// from any edit which failed part way, discards all of it. The callback must
/// use the volume only through its Tx.
let atomic (volume: Volume) (write: bool) (body: Tx -> Result<'a, VfsScope.ScopeError>) : Result<'a, VfsScope.ScopeError> =
    run volume write body

/// Every success is already durable. Beginning a transaction is enough to
/// detect a closed, dropped, revoked or poisoned volume.
let flush (volume: Volume) : Result<unit, VfsScope.ScopeError> = run volume false (fun _ -> Ok ())

/// Total and free pages of the media, which all roots share.
let space (volume: Volume) : Result<int64 * int64, VfsScope.ScopeError> =
    if not (isLive volume) then Error VfsScope.Revoked else tree (BlockTree.space volume.Core.Db)

/// Keep an object, or a named stream on its own account, beyond the loss of its
/// last name. All views of one root share references; different roots do not.
/// Call outside atomic.
let retain (volume: Volume) (id: int64) : unit =
    if isLive volume then
        let state = stateOf volume
        let i = findRef state id
        if i >= 0 then
            let held = state.Refs.[i]
            held.Count <- held.Count + 1
        else state.Refs.Add { Held = id; Count = 1 }

/// Give up one reference, and free whatever only it kept. The reference is gone
/// even on failure: the orphan then waits until its root is next opened. Call
/// outside atomic.
let release (volume: Volume) (id: int64) : Result<unit, VfsScope.ScopeError> =
    let state = stateOf volume
    let i = findRef state id
    if i < 0 then Error (if isLive volume then VfsScope.NotFound else VfsScope.Revoked)
    else
        let held = state.Refs.[i]
        held.Count <- held.Count - 1
        if held.Count = 0 then state.Refs.RemoveAt i
        if not (isLive volume) then Error VfsScope.Revoked
        elif held.Count > 0 || not (mayWrite volume) then Ok ()
        else run volume true (fun tx -> reapMarked tx id)

/// Let the trusted owner of a root veto what paths, documents and open files do
/// to it, through any view. The policy gets the object (for CreateEntry the
/// directory), the stream (the object itself for its default stream, 0 for
/// CreateEntry) and the access. It runs inside a transaction, so it must be pure.
/// The operations by id do not ask. It lasts until the last view is closed.
let setAccessPolicy (volume: Volume) (policy: int64 -> int64 -> Access -> bool) : unit =
    (stateOf volume).Policy <- Some policy

let private infoOf (node: Node) : ObjectInfo =
    { Id = node.Inode; Directory = node.Dir; Links = node.Names; Length = node.Size }

let private entryOf (tx: Tx) (link: Link) : Result<Entry, VfsScope.ScopeError> =
    match follow tx link with
    | Error e -> Error e
    | Ok node ->
        let entry : Entry = { Name = link.Label; Info = infoOf node }
        Ok entry

let info (tx: Tx) (id: int64) : Result<ObjectInfo, VfsScope.ScopeError> =
    match loadNode tx id with
    | Error e -> Error e
    | Ok node -> Ok (infoOf node)

/// The directory which holds a directory; the root holds itself. A file can
/// have several parents, so for a file this is NotDirectory.
let parent (tx: Tx) (id: int64) : Result<int64, VfsScope.ScopeError> =
    match loadNode tx id with
    | Error e -> Error e
    | Ok node when not node.Dir -> Error VfsScope.NotDirectory
    | Ok node when node.Names = 0 -> Error VfsScope.NotFound
    | Ok node -> Ok node.Parent

let lookupEntry (tx: Tx) (parent: int64) (name: byte[]) (fold: byte[] -> byte[]) : Result<Entry option, VfsScope.ScopeError> =
    requireDir tx parent
    |> andThen (fun () -> findSlot tx parent name (Some fold))
    |> andThen (fun slot ->
        match slot.Found with
        | None -> Ok None
        | Some link ->
            match entryOf tx link with
            | Error e -> Error e
            | Ok entry -> Ok (Some entry))

/// All entries of a directory, in the byte order of their folded names.
let entries (tx: Tx) (parent: int64) : Result<Entry[], VfsScope.ScopeError> =
    let found = ResizeArray<Entry>()
    requireDir tx parent
    |> andThen (fun () -> readLinks tx parent)
    |> andThen (fun links ->
        each links (fun link ->
            match entryOf tx link with
            | Error e -> Error e
            | Ok entry ->
                found.Add entry
                Ok ()))
    |> andThen (fun () -> Ok (found.ToArray ()))

let private createAt (tx: Tx) (parent: int64) (name: byte[]) (fold: (byte[] -> byte[]) option) (directory: bool)
    : Result<Node, VfsScope.ScopeError> =
    let insert (slot: Slot) (id: int64) : Result<Node, VfsScope.ScopeError> =
        let node = { Inode = id; Dir = directory; Names = 1; Parent = (if directory then parent else 0L); Size = 0L }
        putNode tx node
        |> andThen (fun () -> enter tx parent slot.Folded id directory name)
        |> andThen (fun () -> Ok node)
    prepare tx
    |> andThen (fun () -> requireDir tx parent)
    |> andThen (fun () -> findSlot tx parent name fold)
    |> andThen (fun slot ->
        if slot.Found.IsSome then Error VfsScope.AlreadyExists
        else settle tx (newId tx |> andThen (fun id -> insert slot id)))

let private unlinkAt (tx: Tx) (parent: int64) (name: byte[]) (fold: (byte[] -> byte[]) option) : Result<unit, VfsScope.ScopeError> =
    let remove (slot: Slot) (node: Node) : Result<unit, VfsScope.ScopeError> =
        match (if node.Dir then requireEmpty tx node.Inode else Ok ()) with
        | Error e -> Error e
        | Ok () ->
            vacate tx parent slot.Folded
            |> andThen (fun () -> dropName tx node)
            |> settle tx
    prepare tx
    |> andThen (fun () -> requireDir tx parent)
    |> andThen (fun () -> findSlot tx parent name fold)
    |> andThen (fun slot ->
        match slot.Found with
        | None -> Error VfsScope.NotFound
        | Some link -> follow tx link |> andThen (fun node -> remove slot node))

// Check that a link to target may take a slot, and find the node it displaces.
let private displaced (tx: Tx) (target: int64) (dir: bool) (found: Link option) (replace: bool)
    : Result<Node option, VfsScope.ScopeError> =
    match found with
    | None -> Ok None
    | Some _ when not replace -> Error VfsScope.AlreadyExists
    | Some old when old.IsDir && not dir -> Error VfsScope.IsDirectory
    | Some old when dir && not old.IsDir -> Error VfsScope.NotDirectory
    | Some old ->
        match follow tx old with
        | Error e -> Error e
        // Two names of one object must have been counted as two.
        | Ok node when node.Inode = target && node.Names < 2 -> Error VfsScope.BackendError
        | Ok node ->
            match (if node.Dir then requireEmpty tx node.Inode else Ok ()) with
            | Error e -> Error e
            | Ok () -> Ok (Some node)

let private dropDisplaced (tx: Tx) (old: Node option) : Result<unit, VfsScope.ScopeError> =
    match old with
    | None -> Ok ()
    | Some node -> dropName tx node

// Refuse to put a directory at or beneath itself, by walking up to the root.
// A corrupt cycle would never end, so compare each parent with a directory
// left behind at growing distances.
let private checkCycle (tx: Tx) (moved: int64) (targetParent: int64) : Result<unit, VfsScope.ScopeError> =
    let mutable current = targetParent
    let mutable behind = targetParent
    let mutable steps = 0L
    let mutable limit = 1L
    let mutable problem : VfsScope.ScopeError option = None
    while current <> rootId && problem.IsNone do
        if current = moved then problem <- Some VfsScope.InvalidPath
        else
            match findNode tx current with
            | Error e -> problem <- Some e
            | Ok (Some node) when node.Dir && node.Names = 1 && node.Parent <> behind ->
                current <- node.Parent
                steps <- steps + 1L
                if steps = limit then
                    behind <- current
                    steps <- 0L
                    limit <- limit * 2L
            | Ok _ -> problem <- Some VfsScope.BackendError
    outcome problem

let private moveAt (tx: Tx) (parent: int64) (name: byte[]) (targetParent: int64) (targetName: byte[])
    (fold: (byte[] -> byte[]) option) (replace: bool) : Result<unit, VfsScope.ScopeError> =
    let reparent (node: Node) : Result<unit, VfsScope.ScopeError> =
        if not node.Dir || parent = targetParent then Ok ()
        else putNode tx { Inode = node.Inode; Dir = true; Names = 1; Parent = targetParent; Size = 0L }
    let relocate (src: Slot) (link: Link) (dst: Slot) (node: Node) : Result<unit, VfsScope.ScopeError> =
        if parent = targetParent && equal src.Folded dst.Folded then
            // The entry stays where it is; at most its spelling changes.
            if equal link.Label targetName then Ok ()
            else settle tx (enter tx parent src.Folded node.Inode node.Dir targetName)
        else
            (if node.Dir then checkCycle tx node.Inode targetParent else Ok ())
            |> andThen (fun () -> displaced tx node.Inode node.Dir dst.Found replace)
            |> andThen (fun old ->
                dropDisplaced tx old
                |> andThen (fun () -> vacate tx parent src.Folded)
                |> andThen (fun () -> enter tx targetParent dst.Folded node.Inode node.Dir targetName)
                |> andThen (fun () -> reparent node)
                |> settle tx)
    prepare tx
    |> andThen (fun () -> requireDir tx parent)
    |> andThen (fun () -> findSlot tx parent name fold)
    |> andThen (fun src ->
        match src.Found with
        | None -> Error VfsScope.NotFound
        | Some link ->
            requireDir tx targetParent
            |> andThen (fun () -> findSlot tx targetParent targetName fold)
            |> andThen (fun dst -> follow tx link |> andThen (fun node -> relocate src link dst node)))

let createObject (tx: Tx) (parent: int64) (name: byte[]) (fold: byte[] -> byte[]) (directory: bool)
    : Result<ObjectInfo, VfsScope.ScopeError> =
    match createAt tx parent name (Some fold) directory with
    | Error e -> Error e
    | Ok node -> Ok (infoOf node)

/// Give a file another name. A detached file which is still retained becomes an
/// ordinary one again. With replace, the new name may displace another file.
let linkObject (tx: Tx) (id: int64) (parent: int64) (name: byte[]) (fold: byte[] -> byte[]) (replace: bool)
    : Result<unit, VfsScope.ScopeError> =
    let insert (node: Node) (slot: Slot) : Result<unit, VfsScope.ScopeError> =
        match slot.Found with
        | Some link when replace && link.Target = id ->
            if equal link.Label name then Ok () else settle tx (enter tx parent slot.Folded id false name)
        | _ when node.Names = 0x7fffffff -> Error VfsScope.EntryLimitExceeded
        | _ ->
            displaced tx id false slot.Found replace
            |> andThen (fun old ->
                dropDisplaced tx old
                |> andThen (fun () -> putNode tx (withNames node (node.Names + 1)))
                |> andThen (fun () -> if node.Names = 0 then removeKey tx (idKey 8uy id) else Ok ())
                |> andThen (fun () -> enter tx parent slot.Folded id false name)
                |> settle tx)
    prepare tx
    |> andThen (fun () -> loadNode tx id)
    |> andThen (fun node ->
        if node.Dir then Error VfsScope.IsDirectory
        else
            requireDir tx parent
            |> andThen (fun () -> findSlot tx parent name (Some fold))
            |> andThen (fun slot -> insert node slot))

/// Move an entry, or only change its spelling. With replace, a file displaces a
/// file and a directory an empty directory. The source name always goes away,
/// even when the target is another name of the same file.
let moveEntry (tx: Tx) (parent: int64) (name: byte[]) (targetParent: int64) (targetName: byte[]) (fold: byte[] -> byte[])
    (replace: bool) : Result<unit, VfsScope.ScopeError> =
    moveAt tx parent name targetParent targetName (Some fold) replace

/// Remove one name of a file, or an empty directory.
let unlinkEntry (tx: Tx) (parent: int64) (name: byte[]) (fold: byte[] -> byte[]) : Result<unit, VfsScope.ScopeError> =
    unlinkAt tx parent name (Some fold)

let getMeta (tx: Tx) (id: int64) (tag: int) : Result<byte[] option, VfsScope.ScopeError> =
    match loadNode tx id with
    | Error e -> Error e
    | Ok _ -> if tx.Version = 1 then Ok None else getKey tx (metaKey id tag)

/// Store one metadata blob or, with None, remove it.
let setMeta (tx: Tx) (id: int64) (tag: int) (value: byte[] option) : Result<unit, VfsScope.ScopeError> =
    let key = metaKey id tag
    prepare tx
    |> andThen (fun () -> loadNode tx id)
    |> andThen (fun _ ->
        match value with
        | Some bytes -> settle tx (putKey tx key bytes)
        | None ->
            match getKey tx key with
            | Error e -> Error e
            | Ok None -> Ok ()
            | Ok (Some _) -> settle tx (removeKey tx key))

let private dataInfo (data: Data) : StreamInfo =
    match data with
    | Default node ->
        let result : StreamInfo = { Name = [||]; Id = node.Inode; Length = node.Size }
        result
    | Named fork ->
        let result : StreamInfo = { Name = fork.Title; Id = fork.Number; Length = fork.Extent }
        result

/// The default stream of a file, then the named ones in the byte order of their
/// folded names. A directory has only named streams.
let streams (tx: Tx) (id: int64) : Result<StreamInfo[], VfsScope.ScopeError> =
    let found = ResizeArray<StreamInfo>()
    loadNode tx id
    |> andThen (fun node ->
        if not node.Dir then found.Add (dataInfo (Default node))
        readForks tx id)
    |> andThen (fun forks ->
        for i = 0 to forks.Count - 1 do found.Add (dataInfo (Named forks.[i]))
        Ok (found.ToArray ()))

let streamInfo (tx: Tx) (streamId: int64) : Result<StreamInfo, VfsScope.ScopeError> =
    match loadData tx streamId with
    | Error e -> Error e
    | Ok data -> Ok (dataInfo data)

let createStream (tx: Tx) (id: int64) (name: byte[]) (fold: byte[] -> byte[]) : Result<StreamInfo, VfsScope.ScopeError> =
    let insert (slot: ForkSlot) (number: int64) : Result<StreamInfo, VfsScope.ScopeError> =
        let fork = { Number = number; Owner = id; Attached = true; Extent = 0L; Title = Array.copy name }
        let raw = Array.zeroCreate<byte> 8
        putInt64 raw 0 number
        putFork tx fork
        |> andThen (fun () -> putKey tx slot.ForkKey raw)
        |> andThen (fun () -> Ok (dataInfo (Named fork)))
    prepare tx
    |> andThen (fun () -> loadNode tx id)
    |> andThen (fun _ -> findForkSlot tx id name (Some fold))
    |> andThen (fun slot ->
        if slot.Stream.IsSome then Error VfsScope.AlreadyExists
        else settle tx (newId tx |> andThen (fun number -> insert slot number)))

/// Remove a named stream. The default stream lives and dies with its file.
let unlinkStream (tx: Tx) (id: int64) (name: byte[]) (fold: byte[] -> byte[]) : Result<unit, VfsScope.ScopeError> =
    prepare tx
    |> andThen (fun () -> loadNode tx id)
    |> andThen (fun _ -> findForkSlot tx id name (Some fold))
    |> andThen (fun slot ->
        match slot.Stream with
        | None -> Error VfsScope.NotFound
        | Some fork ->
            removeKey tx slot.ForkKey
            |> andThen (fun () -> dropFork tx fork)
            |> settle tx)

/// Rename a named stream of one object, or only change its spelling. The stream
/// keeps its id and data. With replace, the new name may displace another named
/// stream, which lives on while it is retained. The default stream has no name,
/// so it can be neither source nor target.
let moveStream (tx: Tx) (id: int64) (oldName: byte[]) (targetName: byte[]) (fold: byte[] -> byte[]) (replace: bool)
    : Result<unit, VfsScope.ScopeError> =
    let retitle (fork: Fork) : Result<unit, VfsScope.ScopeError> =
        putFork tx { Number = fork.Number; Owner = fork.Owner; Attached = true; Extent = fork.Extent; Title = Array.copy targetName }
    let relocate (src: ForkSlot) (fork: Fork) (dst: ForkSlot) : Result<unit, VfsScope.ScopeError> =
        if equal src.ForkKey dst.ForkKey then
            // The index record stays where it is; at most the spelling changes.
            if equal fork.Title targetName then Ok () else settle tx (retitle fork)
        else
            let vacated =
                match dst.Stream with
                | None -> Ok ()
                | Some _ when not replace -> Error VfsScope.AlreadyExists
                // One stream cannot have two names.
                | Some old when old.Number = fork.Number -> Error VfsScope.BackendError
                | Some old -> settle tx (dropFork tx old)
            vacated
            |> andThen (fun () ->
                let raw = Array.zeroCreate<byte> 8
                putInt64 raw 0 fork.Number
                removeKey tx src.ForkKey
                |> andThen (fun () -> putKey tx dst.ForkKey raw)
                |> andThen (fun () -> retitle fork)
                |> settle tx)
    prepare tx
    |> andThen (fun () -> loadNode tx id)
    |> andThen (fun _ -> findForkSlot tx id oldName (Some fold))
    |> andThen (fun src ->
        match src.Stream with
        | None -> Error VfsScope.NotFound
        | Some fork -> findForkSlot tx id targetName (Some fold) |> andThen (fun dst -> relocate src fork dst))

/// Bytes of the data pages a stream occupies: one page for each extent present,
/// however short, and nothing for gaps or metadata.
let allocation (tx: Tx) (streamId: int64) : Result<int64, VfsScope.ScopeError> =
    loadData tx streamId
    |> andThen (fun _ ->
        let mutable bytes = 0L
        visitExtents tx streamId 0L maxInt64 (fun _ ->
            bytes <- bytes + 4096L
            true)
        |> andThen (fun () -> Ok bytes))

/// The start and length of up to limit allocated ranges, in order, and whether
/// there are more. Each extent present counts in full, however little of it is
/// stored. Neighbours are joined, and the result is clipped to the query and to
/// the end of the stream. All bytes outside the ranges read as zero.
let allocatedRanges (tx: Tx) (streamId: int64) (offset: int64) (length: int64) (limit: int)
    : Result<(int64 * int64)[] * bool, VfsScope.ScopeError> =
    if offset < 0L || length < 0L || limit < 0 then Error VfsScope.BackendError
    else
        loadData tx streamId
        |> andThen (fun data ->
            let size = dataSize data
            if offset >= size || length = 0L then Ok ([||], false)
            else
                let width = int64 extentSize
                let finish = offset + min length (size - offset)
                let ranges = ResizeArray<int64 * int64>()
                // The range being joined. There is none while both are -1.
                let mutable from = -1L
                let mutable until = -1L
                let mutable more = false
                visitExtents tx streamId (offset / width) ((finish - 1L) / width + 1L) (fun number ->
                    let at = number * width
                    let first = max at offset
                    // The end of the last representable extent does not fit.
                    let last = if finish - at <= width then finish else at + width
                    if first = until then until <- last
                    elif ranges.Count + (if from < 0L then 0 else 1) = limit then more <- true
                    else
                        if from >= 0L then ranges.Add ((from, until - from))
                        from <- first
                        until <- last
                    not more)
                |> andThen (fun () ->
                    if from >= 0L then ranges.Add ((from, until - from))
                    Ok (ranges.ToArray (), more)))

/// Read up to count bytes; fewer, or none, where the stream ends.
let readStream(tx: Tx) (streamId: int64) (offset: int64) (count: int) : Result<byte[], VfsScope.ScopeError> =
    if offset < 0L || count < 0 then Error VfsScope.BackendError
    else
        match loadData tx streamId with
        | Error e -> Error e
        | Ok data ->
            let size = dataSize data
            if offset >= size then Ok [||] else readBytes tx streamId offset (min (int64 count) (size - offset))

/// Write all of bytes. Writing beyond the end leaves a sparse gap.
let writeStream (tx: Tx) (streamId: int64) (offset: int64) (bytes: byte[]) : Result<unit, VfsScope.ScopeError> =
    if offset < 0L || offset > maxInt64 - int64 bytes.Length then Error VfsScope.BackendError
    else
        let finish = offset + int64 bytes.Length
        prepare tx
        |> andThen (fun () -> loadData tx streamId)
        |> andThen (fun data ->
            if bytes.Length = 0 then Ok ()
            else
                touchStream tx streamId
                writeExtents tx streamId offset bytes
                |> andThen (fun () -> if finish <= dataSize data then Ok () else putSize tx data finish)
                |> settle tx)

/// Growing reads as zeros and stores nothing.
let resizeStream (tx: Tx) (streamId: int64) (size: int64) : Result<unit, VfsScope.ScopeError> =
    if size < 0L then Error VfsScope.BackendError
    else
        prepare tx
        |> andThen (fun () -> loadData tx streamId)
        |> andThen (fun data ->
            let old = dataSize data
            if size = old then Ok ()
            else
                touchStream tx streamId
                (if size > old then Ok () else discardFrom tx streamId size)
                |> andThen (fun () -> putSize tx data size)
                |> settle tx)

/// Zero a range and free the extents it covers. The part beyond the end of the
/// stream is ignored, and the length never changes.
let zeroRange (tx: Tx) (streamId: int64) (offset: int64) (length: int64) : Result<unit, VfsScope.ScopeError> =
    if offset < 0L || length < 0L then Error VfsScope.BackendError
    else
        prepare tx
        |> andThen (fun () -> loadData tx streamId)
        |> andThen (fun data ->
            let size = dataSize data
            if offset >= size || length = 0L then Ok ()
            else
                touchStream tx streamId
                settle tx (zeroExtents tx streamId offset (offset + min length (size - offset))))

// ---------------------------------------------------------------------------
// Files and directories by path
// ---------------------------------------------------------------------------

// Where a path leads, or would lead: a directory and a name in it.
type private Place = { Home: int64; Leaf: byte[]; Here: Link option }

let private kindOf (node: Node) = if node.Dir then VfsScope.Dir else VfsScope.File

// Resolve the first count components, after validating all of them. Reports the
// directory and the name of every entry on the way.
let private walk (tx: Tx) (path: string[]) count (passed: int64 -> byte[] -> unit) : Result<Node, VfsScope.ScopeError> =
    if not (validPath path) then Error VfsScope.InvalidPath
    else
        let mutable link : Link = { Target = rootId; IsDir = true; Label = [||]; Known = Some rootNode }
        let mutable problem : VfsScope.ScopeError option = None
        let mutable i = 0
        while i < count && problem.IsNone do
            if not link.IsDir then problem <- Some VfsScope.NotDirectory
            else
                match findSlot tx link.Target (widen path.[i]) None with
                | Error e -> problem <- Some e
                | Ok slot ->
                    match slot.Found with
                    | None -> problem <- Some VfsScope.NotFound
                    | Some next ->
                        passed link.Target slot.Folded
                        link <- next
            i <- i + 1
        match problem with
        | Some e -> Error e
        | None -> follow tx link

let private resolve (tx: Tx) (path: string[]) count : Result<Node, VfsScope.ScopeError> = walk tx path count (fun _ _ -> ())

// Find the entry a path names, or where it would go. The root has no entry.
let private locate (tx: Tx) (path: string[]) (rootError: VfsScope.ScopeError) : Result<Place, VfsScope.ScopeError> =
    if path.Length = 0 then Error rootError
    else
        match resolve tx path (path.Length - 1) with
        | Error e -> Error e
        | Ok home when not home.Dir -> Error VfsScope.NotDirectory
        | Ok home ->
            let leaf = widen path.[path.Length - 1]
            match findSlot tx home.Inode leaf None with
            | Error e -> Error e
            | Ok slot -> Ok { Home = home.Inode; Leaf = leaf; Here = slot.Found }

// Another name of the file may lie outside the scope and quota this path was
// checked against, so paths can neither observe nor change such a file.
let private requireSole (node: Node) : Result<Node, VfsScope.ScopeError> =
    if node.Names > 1 then Error VfsScope.Denied else Ok node

let private followSole (tx: Tx) (link: Link) : Result<Node, VfsScope.ScopeError> = follow tx link |> andThen requireSole

let private locateFile (tx: Tx) (path: string[]) : Result<Node, VfsScope.ScopeError> =
    match locate tx path VfsScope.IsDirectory with
    | Error e -> Error e
    | Ok place ->
        match place.Here with
        | None -> Error VfsScope.NotFound
        | Some link when link.IsDir -> Error VfsScope.IsDirectory
        | Some link -> followSole tx link

// Read what a window of a stream holds, if the owner of the root agrees.
let private readWindow (tx: Tx) (owner: int64) (stream: int64) (size: int64) (offset: int64) (count: int64)
    : Result<byte[], VfsScope.ScopeError> =
    let n = if offset >= size then 0L else min count (size - offset)
    allow tx owner stream (if n = 0L then ReadData (0L, 0L) else ReadData (offset, n))
    |> andThen (fun () -> readBytes tx stream offset n)

let private allowNew (tx: Tx) (place: Place) : Result<unit, VfsScope.ScopeError> = allow tx place.Home 0L CreateEntry
let private allowReplace (tx: Tx) (node: Node) : Result<unit, VfsScope.ScopeError> = allow tx node.Inode node.Inode ReplaceEntry

// Ask for the bytes from one offset up to another, or only for the kind of
// access if there are none.
let private allowWrite (tx: Tx) (owner: int64) (stream: int64) (from: int64) (finish: int64) : Result<unit, VfsScope.ScopeError> =
    allow tx owner stream (if finish <= from then WriteData (0L, 0L) else WriteData (from, finish - from))

let stat (volume: Volume) (path: string[]) : VfsScope.ScopeResult<VfsScope.Stat> =
    match run volume false (fun tx -> resolve tx path path.Length |> andThen requireSole) with
    | Error e -> VfsScope.Err e
    | Ok node ->
        let result : VfsScope.Stat = { Kind = kindOf node; Size = node.Size }
        VfsScope.Ok result

let private textOf (ascii: byte[]) : string = System.String(Array.init ascii.Length (fun i -> char (int ascii.[i])))

let private pathEntry (tx: Tx) (link: Link) : Result<VfsScope.DirEntry, VfsScope.ScopeError> =
    match narrow link.Label with
    | None -> Error VfsScope.BackendError
    | Some ascii ->
        match followSole tx link with
        | Error e -> Error e
        | Ok node ->
            let entry : VfsScope.DirEntry = { Name = textOf ascii; Kind = kindOf node; Size = node.Size }
            Ok entry

/// Fails, rather than hide an entry, if no path can express one of the names, or
/// if a file has several names.
let list (volume: Volume) (path: string[]) : VfsScope.ScopeResult<VfsScope.DirEntry[]> =
    scoped (run volume false (fun tx ->
        let found = ResizeArray<VfsScope.DirEntry>()
        resolve tx path path.Length
        |> andThen (fun dir -> if dir.Dir then readLinks tx dir.Inode else Error VfsScope.NotDirectory)
        |> andThen (fun links ->
            each links (fun link ->
                match pathEntry tx link with
                | Error e -> Error e
                | Ok entry ->
                    found.Add entry
                    Ok ()))
        |> andThen (fun () -> Ok (found.ToArray ()))))

let mkdir (volume: Volume) (path: string[]) : VfsScope.ScopeResult<unit> =
    scoped (run volume true (fun tx ->
        match locate tx path VfsScope.AlreadyExists with
        | Error e -> Error e
        | Ok place when place.Here.IsSome -> Error VfsScope.AlreadyExists
        | Ok place ->
            match allowNew tx place |> andThen (fun () -> createAt tx place.Home place.Leaf None true) with
            | Error e -> Error e
            | Ok _ -> Ok ()))

let readRange (volume: Volume) (path: string[]) (offset: int64) (count: int) : VfsScope.ScopeResult<byte[]> =
    scoped (run volume false (fun tx ->
        if offset < 0L || count < 0 then Error VfsScope.BackendError
        else
            match locateFile tx path with
            | Error e -> Error e
            | Ok node -> readWindow tx node.Inode node.Inode node.Size offset (int64 count)))

let readFile (volume: Volume) (path: string[]) : VfsScope.ScopeResult<byte[]> =
    scoped (run volume false (fun tx ->
        match locateFile tx path with
        | Error e -> Error e
        | Ok node -> readWindow tx node.Inode node.Inode node.Size 0L node.Size))

/// Create a file, or replace the entire contents of an existing one.
let writeFile (volume: Volume) (path: string[]) (data: byte[]) : VfsScope.ScopeResult<unit> =
    scoped (run volume true (fun tx ->
        locate tx path VfsScope.IsDirectory
        |> andThen (fun place ->
            match place.Here with
            | None -> allowNew tx place |> andThen (fun () -> createAt tx place.Home place.Leaf None false)
            | Some link when link.IsDir -> Error VfsScope.IsDirectory
            | Some link ->
                followSole tx link
                |> andThen (fun node ->
                    allowWrite tx node.Inode node.Inode 0L (max node.Size (int64 data.Length))
                    |> andThen (fun () -> Ok node)))
        |> andThen (fun node ->
            prepare tx
            |> andThen (fun () ->
                touchStream tx node.Inode
                discardFrom tx node.Inode 0L)
            |> andThen (fun () -> writeExtents tx node.Inode 0L data)
            |> andThen (fun () -> putNode tx (withSize node (int64 data.Length)))
            |> settle tx)))

/// Update an existing file. Writing beyond the end leaves a sparse gap. The
/// write is all or nothing, so success always returns data.Length.
let writeRange (volume: Volume) (path: string[]) (offset: int64) (data: byte[]) : VfsScope.ScopeResult<int> =
    scoped (run volume true (fun tx ->
        if offset < 0L || offset > maxInt64 - int64 data.Length then Error VfsScope.BackendError
        else
            match locateFile tx path with
            | Error e -> Error e
            | Ok node ->
                // The gap before the data is written too.
                let from = min offset node.Size
                let finish = if data.Length = 0 then from else offset + int64 data.Length
                let written =
                    allowWrite tx node.Inode node.Inode from finish
                    |> andThen (fun () -> if data.Length = 0 then Ok () else writeStream tx node.Inode offset data)
                match written with
                | Error e -> Error e
                | Ok () -> Ok data.Length))

let truncate (volume: Volume) (path: string[]) (size: int64) : VfsScope.ScopeResult<unit> =
    scoped (run volume true (fun tx ->
        if size < 0L then Error VfsScope.BackendError
        else
            match locateFile tx path with
            | Error e -> Error e
            | Ok node ->
                allowWrite tx node.Inode node.Inode (min size node.Size) (max size node.Size)
                |> andThen (fun () -> if size = node.Size then Ok () else resizeStream tx node.Inode size)))

/// Remove a file or an empty directory.
let unlink (volume: Volume) (path: string[]) : VfsScope.ScopeResult<unit> =
    scoped (run volume true (fun tx ->
        match locate tx path VfsScope.InvalidPath with
        | Error e -> Error e
        | Ok place ->
            match place.Here with
            | None -> Error VfsScope.NotFound
            | Some link ->
                followSole tx link
                |> andThen (fun node -> allowReplace tx node)
                |> andThen (fun () -> unlinkAt tx place.Home place.Leaf None)))

// A directory has one name, so comparing paths finds every possible cycle, even
// where the rest of the new path does not exist.
let private isInside (dir: string[]) (path: string[]) =
    if path.Length <= dir.Length then false
    else
        let mutable i = 0
        while i < dir.Length && dir.[i] = path.[i] do i <- i + 1
        i = dir.Length

let private move (volume: Volume) (oldPath: string[]) (newPath: string[]) clobber : VfsScope.ScopeResult<unit> =
    scoped (run volume true (fun tx ->
        match locate tx oldPath VfsScope.InvalidPath with
        | Error e -> Error e
        | Ok src ->
            match src.Here with
            | None -> Error VfsScope.NotFound
            | Some link when link.IsDir && isInside oldPath newPath -> Error VfsScope.InvalidPath
            | Some link ->
                followSole tx link
                |> andThen (fun node -> allowReplace tx node)
                |> andThen (fun () -> locate tx newPath VfsScope.InvalidPath)
                |> andThen (fun dst ->
                    let target =
                        match dst.Here with
                        | None -> allowNew tx dst
                        | Some old ->
                            followSole tx old
                            |> andThen (fun node -> if clobber then allowReplace tx node else Error VfsScope.AlreadyExists)
                    target |> andThen (fun () -> moveAt tx src.Home src.Leaf dst.Home dst.Leaf None clobber))))

/// Move a file or directory. The new path must not exist.
let rename (volume: Volume) (oldPath: string[]) (newPath: string[]) : VfsScope.ScopeResult<unit> =
    move volume oldPath newPath false

/// Move a file over a file, or a directory over an empty directory. The new
/// path need not exist.
let replace (volume: Volume) (oldPath: string[]) (newPath: string[]) : VfsScope.ScopeResult<unit> =
    move volume oldPath newPath true

// ---------------------------------------------------------------------------
// Documents
//
// A stamp names one observed state: the serial of the watch on its stream, and
// that of the watch on the directory entry which led there. Both watches end
// with the first commit which touches what they observe.
// ---------------------------------------------------------------------------

// What a document path leads to in one transaction: an object, one stream of it,
// and the entry which named it. A projected stream has no entry, so no Key.
type private Sight = { Keeper: int64; Flow: int64; Folder: int64; Key: byte[]; Total: int64 }

// How a provider finds documents, by path and again by the ids once found.
type private Selector = {
    See: Tx -> string[] -> Result<Sight, VfsScope.ScopeError>
    // The current path of an object which was first seen at the given one.
    Seek: Tx -> string[] -> int64 -> Result<string[], VfsScope.ScopeError>
    Saves: bool
}

type private Hold = { mutable Holding: bool }

// Deeper trees can exist, but only a corrupt one is likely to get here.
let private maxClimb = 1024

let private inspect (volume: Volume) (stillLive: unit -> bool) (body: Tx -> Result<'a, VfsScope.ScopeError>)
    : Result<'a, VfsScope.ScopeError> =
    if not (stillLive ()) then Error VfsScope.Revoked
    else
        match run volume false body with
        | Ok _ when not (stillLive ()) -> Error VfsScope.Revoked
        | result -> result

// For someone who has seen a file at a path, its absence is a change.
let private lost (change: VfsScope.ScopeError) (r: Result<'a, VfsScope.ScopeError>) : Result<'a, VfsScope.ScopeError> =
    match r with
    | Error VfsScope.NotFound | Error VfsScope.NotDirectory | Error VfsScope.IsDirectory -> Error change
    | _ -> r

let private seeFile (tx: Tx) (path: string[]) : Result<Sight, VfsScope.ScopeError> =
    locate tx path VfsScope.IsDirectory
    |> andThen (fun place ->
        match place.Here with
        | None -> Error VfsScope.NotFound
        | Some link when link.IsDir -> Error VfsScope.IsDirectory
        | Some link ->
            followSole tx link
            |> andThen (fun node ->
                Ok { Keeper = node.Inode; Flow = node.Inode; Folder = place.Home; Key = place.Leaf; Total = node.Size }))

// The entry in a key range which leads to an object: its directory and name.
let private entryTo (tx: Tx) (lower: byte[]) (upper: byte[]) (id: int64) : Result<(int64 * byte[]) option, VfsScope.ScopeError> =
    let kind = entryKind tx
    let mutable found : (int64 * byte[]) option = None
    let mutable valid = true
    let result =
        BlockTree.scan tx.Store lower (Some upper) (fun key raw ->
            match (if key.Length < 9 then None elif kind = 1uy then decodeOld key raw else decodeLink raw) with
            | None -> valid <- false
            | Some link -> if link.Target = id then found <- Some (getInt64 key 1, link.Label)
            valid && found.IsNone)
    match tree result with
    | Error e -> Error e
    | Ok () -> if valid then Ok found else Error VfsScope.BackendError

// The path of a file with one name. A file does not know its directory, so the
// first step may read every entry, though no data. Directories know theirs.
let private climb (tx: Tx) (file: int64) : Result<string[], VfsScope.ScopeError> =
    let kind = entryKind tx
    let names = ResizeArray<string>()
    let mutable current = file
    let mutable lower : byte[] = [| kind |]
    let mutable upper : byte[] = [| kind + 1uy |]
    let mutable problem : VfsScope.ScopeError option = None
    while current <> rootId && problem.IsNone do
        match entryTo tx lower upper current with
        | Error e -> problem <- Some e
        | Ok None -> problem <- Some VfsScope.BackendError
        | Ok (Some _) when names.Count = maxClimb -> problem <- Some VfsScope.BackendError
        | Ok (Some (home, label)) ->
            match narrow label with
            | None -> problem <- Some VfsScope.InvalidPath
            | Some ascii ->
                names.Add (textOf ascii)
                current <- home
                if home <> rootId then
                    match findNode tx home with
                    | Error e -> problem <- Some e
                    | Ok (Some node) when node.Dir && node.Names = 1 ->
                        lower <- idKey kind node.Parent
                        upper <- idKey kind (node.Parent + 1L)
                    | Ok _ -> problem <- Some VfsScope.BackendError
    match problem with
    | Some e -> Error e
    | None -> Ok (Array.init names.Count (fun i -> names.[names.Count - 1 - i]))

let private seekFile (tx: Tx) (path: string[]) (id: int64) : Result<string[], VfsScope.ScopeError> =
    match resolve tx path path.Length with
    | Ok node when node.Inode = id -> requireSole node |> andThen (fun _ -> Ok (Array.copy path))
    | Ok _ | Error VfsScope.NotFound | Error VfsScope.NotDirectory ->
        match findNode tx id with
        | Error e -> Error e
        | Ok (Some node) when node.Names > 0 -> requireSole node |> andThen (fun _ -> climb tx id)
        | Ok _ -> Error VfsScope.Changed
    | Error e -> Error e

// Call after the transaction which saw it has ended. This cannot fail. A stamp
// can outlive its session: a document goes on with the one its draft returned.
// So Resolve depends on the volume alone, and the core checks who is asking.
let private stampOf (volume: Volume) (selector: Selector) (path: string[]) (sight: Sight) : VfsScope.DocumentStamp =
    let state = stateOf volume
    let watch = observe state state.Streams sight.Flow sight.Keeper noBytes
    // A projected stream never moves within its provider.
    let slot = if sight.Key.Length = 0 then sight.Flow else (observe state state.Slots sight.Folder 0L sight.Key).Serial
    let origin = Array.copy path
    let stamp : VfsScope.DocumentStamp =
        { Revision = watch.Serial
          Slot = slot
          Length = sight.Total
          Resolve = (fun () -> scoped (run volume false (fun tx -> selector.Seek tx origin sight.Keeper))) }
    stamp

// Serials are unique within a root, so one names both a stream and its state.
let private hasRevision (tx: Tx) (sight: Sight) (stamp: VfsScope.DocumentStamp) =
    let i = findWatch tx.Shared.Streams sight.Flow noBytes
    i >= 0 && tx.Shared.Streams.[i].Serial = stamp.Revision

let private hasSlot (tx: Tx) (place: Place) (stamp: VfsScope.DocumentStamp) =
    let i = findWatch tx.Shared.Slots place.Home place.Leaf
    i >= 0 && tx.Shared.Slots.[i].Serial = stamp.Slot

let private checkPatch (patch: VfsScope.DraftPatch) (size: int64) : Result<unit, VfsScope.ScopeError> =
    let mutable sound = patch.BaseLength >= 0L && patch.BaseLength <= size && patch.FinalLength >= 0L
    let mutable last = 0L
    let mutable i = 0
    while sound && i < patch.Ranges.Length do
        let range = patch.Ranges.[i]
        let count = int64 range.Bytes.Length
        if range.Offset < last || range.Offset > patch.FinalLength - count then sound <- false
        else last <- range.Offset + count
        i <- i + 1
    if sound then Ok () else Error VfsScope.InvalidRange

let private eachRange (patch: VfsScope.DraftPatch) (action: int64 -> byte[] -> Result<unit, VfsScope.ScopeError>)
    : Result<unit, VfsScope.ScopeError> =
    let mutable problem : VfsScope.ScopeError option = None
    let mutable i = 0
    while i < patch.Ranges.Length && problem.IsNone do
        let range = patch.Ranges.[i]
        match action range.Offset range.Bytes with
        | Error e -> problem <- Some e
        | Ok () -> i <- i + 1
    outcome problem

// Ask for every range which a sound patch cuts off, zeroes or overlays.
let private allowPatch (tx: Tx) (sight: Sight) (patch: VfsScope.DraftPatch) : Result<unit, VfsScope.ScopeError> =
    let kept = min patch.BaseLength patch.FinalLength
    let finish = max sight.Total patch.FinalLength
    allowWrite tx sight.Keeper sight.Flow kept finish
    |> andThen (fun () ->
        eachRange patch (fun offset bytes -> allowWrite tx sight.Keeper sight.Flow offset (offset + int64 bytes.Length)))

let private applyPatch (tx: Tx) (stream: int64) (patch: VfsScope.DraftPatch) : Result<unit, VfsScope.ScopeError> =
    resizeStream tx stream patch.BaseLength
    |> andThen (fun () -> resizeStream tx stream patch.FinalLength)
    |> andThen (fun () -> eachRange patch (fun offset bytes -> writeStream tx stream offset bytes))

let private patched (sight: Sight) (patch: VfsScope.DraftPatch) : Sight =
    { Keeper = sight.Keeper; Flow = sight.Flow; Folder = sight.Folder; Key = sight.Key; Total = patch.FinalLength }

// Edit a stream in place. It keeps its id, its names and its neighbours.
let private editAt (tx: Tx) (selector: Selector) (path: string[]) (stamp: VfsScope.DocumentStamp) (patch: VfsScope.DraftPatch)
    : Result<Sight, VfsScope.ScopeError> =
    selector.See tx path
    |> lost VfsScope.Conflict
    |> andThen (fun sight ->
        if not (hasRevision tx sight stamp) then Error VfsScope.Conflict
        else
            checkPatch patch sight.Total
            |> andThen (fun () -> allowPatch tx sight patch)
            |> andThen (fun () -> applyPatch tx sight.Flow patch)
            |> andThen (fun () -> Ok (patched sight patch)))

// Put a new file into the approved entry: an absent one, or that of the approved
// file. Whoever still holds the old file keeps it.
let private saveAt (tx: Tx) (path: string[]) (expected: VfsScope.DocumentStamp option) (patch: VfsScope.DraftPatch)
    : Result<Sight, VfsScope.ScopeError> =
    let vacated (place: Place) : Result<unit, VfsScope.ScopeError> =
        match expected with
        | None -> if place.Here.IsSome then Error VfsScope.Conflict else allowNew tx place
        | Some stamp ->
            match place.Here with
            | Some link when not link.IsDir ->
                followSole tx link
                |> andThen (fun node ->
                    let sight = { Keeper = node.Inode; Flow = node.Inode; Folder = place.Home; Key = place.Leaf; Total = node.Size }
                    if hasSlot tx place stamp && hasRevision tx sight stamp then allowReplace tx node
                    else Error VfsScope.Conflict)
                |> andThen (fun () -> unlinkAt tx place.Home place.Leaf None)
            | _ -> Error VfsScope.Conflict
    let place =
        let found = locate tx path VfsScope.InvalidPath
        if expected.IsSome then lost VfsScope.Conflict found else found
    checkPatch patch 0L
    |> andThen (fun () -> place)
    |> andThen (fun place ->
        vacated place
        |> andThen (fun () -> createAt tx place.Home place.Leaf None false)
        |> andThen (fun node ->
            let sight = { Keeper = node.Inode; Flow = node.Inode; Folder = place.Home; Key = place.Leaf; Total = 0L }
            applyPatch tx node.Inode patch |> andThen (fun () -> Ok (patched sight patch))))

// Commit one write transaction unless the grant or the volume is revoked before
// its superblock is written. After that, any failure leaves the outcome open.
let private publishing (volume: Volume) (stillLive: unit -> bool) (body: Tx -> Result<Sight, VfsScope.ScopeError>)
    : Result<Sight, VfsScope.ScopeError> =
    let gate = volume.Core.Gate
    // Only a callback of another publication can find the gate in use.
    if gate.Permit.IsSome || gate.Begun then Error VfsScope.BackendError
    else
        let permitted () = stillLive () && isLive volume
        let leave () =
            let begun = gate.Begun
            gate.Permit <- None
            gate.Begun <- false
            begun
        let guarded (tx: Tx) : Result<Sight, VfsScope.ScopeError> =
            match body tx with
            | Ok _ when not (permitted ()) -> Error VfsScope.Revoked
            | result -> result
        gate.Permit <- Some permitted
#if RBT
        let result = run volume true guarded
#else
        // Where a hosted device throws, BlockTree cannot tell that the new root
        // may be on the media. Nothing may write over it: end the mount.
        let result =
            try run volume true guarded
            with _ ->
                if leave () then
                    volume.Core.Mounted <- false
                    Error VfsScope.Uncertain
                else reraise ()
#endif
        match result with
        | Error _ when leave () -> Error VfsScope.Uncertain
        | _ ->
            leave () |> ignore
            result

let private publish (volume: Volume) (selector: Selector) (stillLive: unit -> bool) (path: string[])
    (expected: VfsScope.DocumentStamp option) (patch: VfsScope.DraftPatch) (authorize: unit -> VfsScope.ScopeResult<unit>)
    : VfsScope.ScopeResult<VfsScope.DocumentStamp> =
    if not selector.Saves && (patch.IsSave || expected.IsNone) then VfsScope.Err VfsScope.Unsupported
    elif not (stillLive ()) || not (isLive volume) then VfsScope.Err VfsScope.Revoked
    elif not (mayWrite volume) then VfsScope.Err VfsScope.Denied
    else
        match authorize () with
        | VfsScope.Err e -> VfsScope.Err e
        | VfsScope.Ok () ->
            let written =
                publishing volume stillLive (fun tx ->
                    match expected with
                    | Some stamp when not patch.IsSave -> editAt tx selector path stamp patch
                    | _ -> saveAt tx path expected patch)
            match written with
            | Error e -> VfsScope.Err e
            | Ok sight -> VfsScope.Ok (stampOf volume selector path sight)

// Find a document which may be read at all.
let private seeReadable (volume: Volume) (selector: Selector) (stillLive: unit -> bool) (path: string[])
    : Result<Sight, VfsScope.ScopeError> =
    inspect volume stillLive (fun tx ->
        selector.See tx path
        |> andThen (fun sight ->
            allow tx sight.Keeper sight.Flow (ReadData (0L, 0L))
            |> andThen (fun () -> Ok sight)))

let private probe (volume: Volume) (selector: Selector) (stillLive: unit -> bool) (path: string[])
    : VfsScope.ScopeResult<VfsScope.DocumentStamp> =
    match seeReadable volume selector stillLive path with
    | Error e -> VfsScope.Err e
    | Ok sight -> VfsScope.Ok (stampOf volume selector path sight)

let private readRevision (volume: Volume) (selector: Selector) (stillLive: unit -> bool) (path: string[])
    (stamp: VfsScope.DocumentStamp) (offset: int64) (count: int) : VfsScope.ScopeResult<byte[]> =
    if offset < 0L || count < 0 then VfsScope.Err VfsScope.InvalidRange
    else
        scoped (inspect volume stillLive (fun tx ->
            selector.See tx path
            |> lost VfsScope.Changed
            |> andThen (fun sight ->
                if not (hasRevision tx sight stamp) then Error VfsScope.Changed
                else readWindow tx sight.Keeper sight.Flow sight.Total offset (int64 count))))

let private importWhole (volume: Volume) (selector: Selector) (stillLive: unit -> bool) (path: string[]) (limit: int)
    : VfsScope.ScopeResult<byte[]> =
    if limit < 0 then VfsScope.Err VfsScope.InvalidRange
    else
        scoped (inspect volume stillLive (fun tx ->
            selector.See tx path
            |> andThen (fun sight ->
                if sight.Total > int64 limit then Error VfsScope.QuotaExceeded
                else readWindow tx sight.Keeper sight.Flow sight.Total 0L sight.Total)))

// One transaction on an open file, which needs neither a name nor a stamp.
let private withHeld (volume: Volume) (stillLive: unit -> bool) (hold: Hold) (stream: int64)
    (body: Tx -> int64 -> Result<'a, VfsScope.ScopeError>) : VfsScope.ScopeResult<'a> =
    if not hold.Holding then VfsScope.Err VfsScope.Closed
    else
        scoped (inspect volume stillLive (fun tx ->
            loadData tx stream |> andThen (fun data -> body tx (dataSize data))))

// References keep the object and its stream until Release, whatever becomes of
// their names. A stream goes first, so that its object can go with it.
let private openLive (volume: Volume) (selector: Selector) (stillLive: unit -> bool) (path: string[])
    : VfsScope.ScopeResult<VfsScope.LiveFile> =
    match seeReadable volume selector stillLive path with
    | Error e -> VfsScope.Err e
    | Ok _ when not (isLive volume) -> VfsScope.Err VfsScope.Revoked
    | Ok sight ->
        let hold = { Holding = true }
        let named = sight.Flow <> sight.Keeper
        retain volume sight.Keeper
        if named then retain volume sight.Flow
        let file : VfsScope.LiveFile =
            { SizeNow = (fun () -> withHeld volume stillLive hold sight.Flow (fun _ size -> Ok size))
              ReadAt = (fun offset count ->
                if offset < 0L || count < 0 then VfsScope.Err VfsScope.InvalidRange
                else
                    withHeld volume stillLive hold sight.Flow (fun tx size ->
                        readWindow tx sight.Keeper sight.Flow size offset (int64 count)))
              Release = (fun () ->
                if hold.Holding then
                    hold.Holding <- false
                    if named then release volume sight.Flow |> ignore
                    release volume sight.Keeper |> ignore) }
        VfsScope.Ok file

let private capabilities (volume: Volume) (selector: Selector) : VfsScope.DocumentCapabilities =
    let reads = isLive volume
    let writes = reads && mayWrite volume
    let result : VfsScope.DocumentCapabilities =
        { OpenFile = reads
          ImportBlob = reads
          ReadDocument = reads
          EditDocument = writes
          CreateTarget = writes && selector.Saves
          ReplaceTarget = writes && selector.Saves }
    result

let private documentHooks (volume: Volume) (selector: Selector) (stillLive: unit -> bool) : VfsScope.DocumentHooks =
    let hooks : VfsScope.DocumentHooks =
        { Capabilities = (fun _ -> capabilities volume selector)
          Probe = (fun path -> probe volume selector stillLive path)
          ReadRevision = (fun path stamp offset count -> readRevision volume selector stillLive path stamp offset count)
          Publish = (fun path expected patch authorize -> publish volume selector stillLive path expected patch authorize)
          OpenLive = (fun path -> openLive volume selector stillLive path)
          Import = (fun path limit -> importWhole volume selector stillLive path limit) }
    hooks

// Watch every entry on the way to a directory. Together they tell whether the
// path still leads to it, without any I/O.
let private anchor (volume: Volume) (path: string[]) : VfsScope.ScopeResult<unit -> bool> =
    let homes = ResizeArray<int64>()
    let names = ResizeArray<byte[]>()
    let found =
        run volume false (fun tx ->
            walk tx path path.Length (fun home folded ->
                homes.Add home
                names.Add folded)
            |> andThen (fun node -> if node.Dir then Ok () else Error VfsScope.NotDirectory))
    match found with
    | Error e -> VfsScope.Err e
    | Ok () ->
        let state = stateOf volume
        let chain = ResizeArray<Watch>()
        for i = 0 to homes.Count - 1 do chain.Add (observe state state.Slots homes.[i] 0L names.[i])
        VfsScope.Ok (fun () ->
            let mutable i = 0
            while i < chain.Count && chain.[i].Current do i <- i + 1
            i = chain.Count && isLive volume)

/// Expose this volume or view through scoped grants.
let provider (volume: Volume) : VfsScope.Provider =
    let store : VfsScope.BackingStore =
        { Stat = stat volume
          List = list volume
          ReadFile = readFile volume
          WriteFile = writeFile volume
          Delete = unlink volume
          Mkdir = mkdir volume }
    let flushed () =
        match flush volume with
        | Ok () -> true
        | Error _ -> false
    VfsScope.createDurableProvider
        store (rename volume) (truncate volume) (readRange volume) (writeRange volume) (replace volume) flushed
    |> VfsScope.withLiveness (fun () -> isLive volume)
    |> VfsScope.withDirectoryAnchor (anchor volume)
    |> VfsScope.withSessionDocumentHooks (documentHooks volume { See = seeFile; Seek = seekFile; Saves = true })

// The only name in a projection of one stream.
let private streamLeaf = "stream"

// The path only selects the leaf. What it leads to is fixed by the ids, as long
// as the stream belongs to its object and the object has a name.
let private seeStream (owner: int64) (stream: int64) (tx: Tx) (path: string[]) : Result<Sight, VfsScope.ScopeError> =
    if path.Length = 0 then Error VfsScope.IsDirectory
    elif path.Length > 1 || path.[0] <> streamLeaf then Error VfsScope.NotFound
    else
        loadNode tx owner
        |> andThen (fun node ->
            if node.Names = 0 then Error VfsScope.NotFound
            else
                match findFork tx stream with
                | Error e -> Error e
                | Ok (Some fork) when fork.Attached && fork.Owner = owner ->
                    Ok { Keeper = owner; Flow = stream; Folder = 0L; Key = noBytes; Total = fork.Extent }
                | Ok _ -> Error VfsScope.NotFound)

/// Expose one existing named stream, and nothing else, as the file "stream" in
/// an otherwise empty root. For trusted issuers: the path and the exact UTF-16LE
/// name select the stream once. The provider then stays with that object and
/// stream through any renaming, and never follows either name to another. The
/// stream can be read and edited as a document, but not replaced or removed.
let streamProvider (volume: Volume) (path: string[]) (streamName: byte[]) : VfsScope.ScopeResult<VfsScope.Provider> =
    let chosen =
        run volume false (fun tx ->
            if not (validWide streamName) then Error VfsScope.InvalidPath
            else
                resolve tx path path.Length
                |> andThen (fun node ->
                    readForks tx node.Inode
                    |> andThen (fun forks ->
                        // The index is folded in a way unknown here, so compare titles.
                        let mutable i = 0
                        while i < forks.Count && not (equal forks.[i].Title streamName) do i <- i + 1
                        if i = forks.Count then Error VfsScope.NotFound else Ok (node.Inode, forks.[i].Number))))
    match chosen with
    | Error e -> VfsScope.Err e
    | Ok (owner, stream) ->
        let see = seeStream owner stream
        let seek (tx: Tx) (path: string[]) (_: int64) : Result<string[], VfsScope.ScopeError> =
            see tx path |> lost VfsScope.Changed |> andThen (fun _ -> Ok [| streamLeaf |])
        let statLeaf (path: string[]) : VfsScope.ScopeResult<VfsScope.Stat> =
            scoped (run volume false (fun tx ->
                if path.Length = 0 then
                    let result : VfsScope.Stat = { Kind = VfsScope.Dir; Size = 0L }
                    Ok result
                else
                    see tx path
                    |> andThen (fun sight ->
                        let result : VfsScope.Stat = { Kind = VfsScope.File; Size = sight.Total }
                        Ok result)))
        let listRoot (path: string[]) : VfsScope.ScopeResult<VfsScope.DirEntry[]> =
            scoped (run volume false (fun tx ->
                if path.Length > 0 then see tx path |> andThen (fun _ -> Error VfsScope.NotDirectory)
                else
                    match see tx [| streamLeaf |] with
                    | Error VfsScope.NotFound -> Ok [||]
                    | Error e -> Error e
                    | Ok sight ->
                        let entry : VfsScope.DirEntry = { Name = streamLeaf; Kind = VfsScope.File; Size = sight.Total }
                        Ok [| entry |]))
        let readAll (path: string[]) : VfsScope.ScopeResult<byte[]> =
            scoped (run volume false (fun tx ->
                see tx path |> andThen (fun sight -> readWindow tx owner stream sight.Total 0L sight.Total)))
        let readPart (path: string[]) (offset: int64) (count: int) : VfsScope.ScopeResult<byte[]> =
            scoped (run volume false (fun tx ->
                if offset < 0L || count < 0 then Error VfsScope.BackendError
                else see tx path |> andThen (fun sight -> readWindow tx owner stream sight.Total offset (int64 count))))
        let anchorRoot (path: string[]) : VfsScope.ScopeResult<unit -> bool> =
            if path.Length = 0 then VfsScope.Ok (fun () -> isLive volume)
            else
                match statLeaf path with
                | VfsScope.Err e -> VfsScope.Err e
                | VfsScope.Ok _ -> VfsScope.Err VfsScope.NotDirectory
        let store : VfsScope.BackingStore =
            { Stat = statLeaf
              List = listRoot
              ReadFile = readAll
              WriteFile = (fun _ _ -> VfsScope.Err VfsScope.Denied)
              Delete = (fun _ -> VfsScope.Err VfsScope.Denied)
              Mkdir = (fun _ -> VfsScope.Err VfsScope.Denied) }
        VfsScope.createProviderWithReadRange store readPart
        |> VfsScope.withWritePolicy (fun _ -> mayWrite volume)
        |> VfsScope.withLiveness (fun () -> isLive volume)
        |> VfsScope.withDirectoryAnchor anchorRoot
        |> VfsScope.withSessionDocumentHooks (documentHooks volume { See = see; Seek = seek; Saves = false })
        |> VfsScope.Ok

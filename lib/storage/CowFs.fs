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

type private Ref = { Held: int64; mutable Count: int }
// What all views of one root share: its references, and whether version 2 has
// been read from a committed root. A root never returns to version 1.
type private RootState = { Refs: ResizeArray<Ref>; mutable Upgraded: bool }

// All open views of one named root share a token. Dropping the root kills the
// token, so an old view can never bind to a later root of the same name.
type private Token = { Root: byte[]; Writable: bool; State: RootState; mutable Live: bool; mutable Views: int }
type private Core = {
    Db: BlockTree.Database
    Device: BlockClient.Device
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

let private run (volume: Volume) write (body: Tx -> Result<'a, VfsScope.ScopeError>) : Result<'a, VfsScope.ScopeError> =
    let state = stateOf volume
    transact volume write (fun store ->
        match readVersion state store with
        | Error e -> Error e
        | Ok version ->
            let tx = { Store = store; Shared = state; Version = version; Broken = None }
            match body tx with
            | Error e -> Error e
            | Ok value ->
                match tx.Broken with
                | Some e -> Error e
                | None -> Ok value)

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
    elif isHeld tx node.Inode then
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

let private newState () : RootState = { Refs = ResizeArray<Ref>(); Upgraded = false }

let private mountPrimary (device: BlockClient.Device) (db: BlockTree.Database) : Volume =
    { Core = { Db = db; Device = device; Primary = newState (); Tokens = ResizeArray<Token>(); Mounted = true }
      Token = None
      Open = true }

/// Initialize blank media. If interrupted before the signature commits, the
/// media is neither blank nor a CowFs volume, and must be wiped to try again.
let format (device: BlockClient.Device) : VfsScope.ScopeResult<Volume> =
    match BlockTree.format device with
    | Error e -> VfsScope.Err (scopeError e)
    | Ok db ->
        let volume = mountPrimary device db
        match transact volume true (fun tx -> tree (BlockTree.put tx superKey (encodeSuper 2 (rootId + 1L)))) with
        | Error e -> VfsScope.Err e
        | Ok () -> VfsScope.Ok volume

/// Open existing media. Never formats or upgrades; refuses anything without our
/// signature and a known version. Frees what a crash left detached.
let openVolume (device: BlockClient.Device) : VfsScope.ScopeResult<Volume> =
    match BlockTree.openVolume device with
    | Error e -> VfsScope.Err (scopeError e)
    | Ok db ->
        let volume = mountPrimary device db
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
        |> andThen (fun () -> putLink tx parent slot.Folded id directory name)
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
            removeKey tx (nameKey 4uy parent slot.Folded)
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
            else settle tx (putLink tx parent src.Folded node.Inode node.Dir targetName)
        else
            (if node.Dir then checkCycle tx node.Inode targetParent else Ok ())
            |> andThen (fun () -> displaced tx node.Inode node.Dir dst.Found replace)
            |> andThen (fun old ->
                dropDisplaced tx old
                |> andThen (fun () -> removeKey tx (nameKey 4uy parent src.Folded))
                |> andThen (fun () -> putLink tx targetParent dst.Folded node.Inode node.Dir targetName)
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
            if equal link.Label name then Ok () else settle tx (putLink tx parent slot.Folded id false name)
        | _ when node.Names = 0x7fffffff -> Error VfsScope.EntryLimitExceeded
        | _ ->
            displaced tx id false slot.Found replace
            |> andThen (fun old ->
                dropDisplaced tx old
                |> andThen (fun () -> putNode tx (withNames node (node.Names + 1)))
                |> andThen (fun () -> if node.Names = 0 then removeKey tx (idKey 8uy id) else Ok ())
                |> andThen (fun () -> putLink tx parent slot.Folded id false name)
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
let allocatedBytes (tx: Tx) (streamId: int64) : Result<int64, VfsScope.ScopeError> =
    loadData tx streamId
    |> andThen (fun _ ->
        let mutable bytes = 0L
        visitExtents tx streamId 0L maxInt64 (fun _ ->
            bytes <- bytes + 4096L
            true)
        |> andThen (fun () -> Ok bytes))

/// The older name of allocatedBytes.
let allocation (tx: Tx) (streamId: int64) : Result<int64, VfsScope.ScopeError> = allocatedBytes tx streamId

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
            else settle tx (zeroExtents tx streamId offset (offset + min length (size - offset))))

// ---------------------------------------------------------------------------
// Files and directories by path
// ---------------------------------------------------------------------------

// Where a path leads, or would lead: a directory and a name in it.
type private Place = { Home: int64; Leaf: byte[]; Here: Link option }

let private kindOf (node: Node) = if node.Dir then VfsScope.Dir else VfsScope.File

// Resolve the first count components, after validating all of them.
let private resolve (tx: Tx) (path: string[]) count : Result<Node, VfsScope.ScopeError> =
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
                    | Some next -> link <- next
            i <- i + 1
        match problem with
        | Some e -> Error e
        | None -> follow tx link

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

let stat (volume: Volume) (path: string[]) : VfsScope.ScopeResult<VfsScope.Stat> =
    match run volume false (fun tx -> resolve tx path path.Length |> andThen requireSole) with
    | Error e -> VfsScope.Err e
    | Ok node ->
        let result : VfsScope.Stat = { Kind = kindOf node; Size = node.Size }
        VfsScope.Ok result

let private pathEntry (tx: Tx) (link: Link) : Result<VfsScope.DirEntry, VfsScope.ScopeError> =
    match narrow link.Label with
    | None -> Error VfsScope.BackendError
    | Some ascii ->
        match followSole tx link with
        | Error e -> Error e
        | Ok node ->
            let name = System.String(Array.init ascii.Length (fun i -> char (int ascii.[i])))
            let entry : VfsScope.DirEntry = { Name = name; Kind = kindOf node; Size = node.Size }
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
            match createAt tx place.Home place.Leaf None true with
            | Error e -> Error e
            | Ok _ -> Ok ()))

let readRange (volume: Volume) (path: string[]) (offset: int64) (count: int) : VfsScope.ScopeResult<byte[]> =
    scoped (run volume false (fun tx ->
        if offset < 0L || count < 0 then Error VfsScope.BackendError
        else
            match locateFile tx path with
            | Error e -> Error e
            | Ok node when offset >= node.Size -> Ok [||]
            | Ok node -> readBytes tx node.Inode offset (min (int64 count) (node.Size - offset))))

let readFile (volume: Volume) (path: string[]) : VfsScope.ScopeResult<byte[]> =
    scoped (run volume false (fun tx ->
        match locateFile tx path with
        | Error e -> Error e
        | Ok node -> readBytes tx node.Inode 0L node.Size))

/// Create a file, or replace the entire contents of an existing one.
let writeFile (volume: Volume) (path: string[]) (data: byte[]) : VfsScope.ScopeResult<unit> =
    scoped (run volume true (fun tx ->
        locate tx path VfsScope.IsDirectory
        |> andThen (fun place ->
            match place.Here with
            | None -> createAt tx place.Home place.Leaf None false
            | Some link when link.IsDir -> Error VfsScope.IsDirectory
            | Some link -> followSole tx link)
        |> andThen (fun node ->
            prepare tx
            |> andThen (fun () -> discardFrom tx node.Inode 0L)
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
            | Ok _ when data.Length = 0 -> Ok 0
            | Ok node ->
                match writeStream tx node.Inode offset data with
                | Error e -> Error e
                | Ok () -> Ok data.Length))

let truncate (volume: Volume) (path: string[]) (size: int64) : VfsScope.ScopeResult<unit> =
    scoped (run volume true (fun tx ->
        if size < 0L then Error VfsScope.BackendError
        else
            match locateFile tx path with
            | Error e -> Error e
            | Ok node when size = node.Size -> Ok ()
            | Ok node -> resizeStream tx node.Inode size))

/// Remove a file or an empty directory.
let unlink (volume: Volume) (path: string[]) : VfsScope.ScopeResult<unit> =
    scoped (run volume true (fun tx ->
        match locate tx path VfsScope.InvalidPath with
        | Error e -> Error e
        | Ok place ->
            match place.Here with
            | None -> Error VfsScope.NotFound
            | Some link -> followSole tx link |> andThen (fun _ -> unlinkAt tx place.Home place.Leaf None)))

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
                |> andThen (fun _ -> locate tx newPath VfsScope.InvalidPath)
                |> andThen (fun dst ->
                    let target =
                        match dst.Here with
                        | None -> Ok ()
                        | Some old -> followSole tx old |> andThen (fun _ -> if clobber then Ok () else Error VfsScope.AlreadyExists)
                    target |> andThen (fun () -> moveAt tx src.Home src.Leaf dst.Home dst.Leaf None clobber))))

/// Move a file or directory. The new path must not exist.
let rename (volume: Volume) (oldPath: string[]) (newPath: string[]) : VfsScope.ScopeResult<unit> =
    move volume oldPath newPath false

/// Move a file over a file, or a directory over an empty directory. The new
/// path need not exist.
let replace (volume: Volume) (oldPath: string[]) (newPath: string[]) : VfsScope.ScopeResult<unit> =
    move volume oldPath newPath true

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

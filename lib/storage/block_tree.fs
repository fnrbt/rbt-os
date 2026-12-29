module BlockTree

// One provider owns the volume and serializes calls.
// Transactions may overlap: each reader pins its root, a single writer edits
// private paths. Only immutable pages are shared. No persistent free list:
// at mount an ownership walk reconstructs it and checks the entire tree.
//
// Named roots live in a second tree, the catalog, whose address sits beside
// the primary root in the superblock. Roots share pages, including overflow
// chains; a page is reclaimed with its last incoming reference.
type ErrorCode =
    | Storage of BlockClient.BlockError | Invalid | Corrupt | Full | Busy
    | Closed | ReadOnly | Uncertain | Conflict

let private size = 4096
let private header = 40
let private payload = size - header
let private maxKey = 1024
let private inlineLimit = 768
let private magic = 0x31425452 // RTB1
let private super = -2
let private overflow = -1
// Set in the superblock's level field while a catalog exists. Software which
// predates named roots rejects such a level instead of reusing their pages.
let private catalogFlag = 256
let private maxLevel = 64
let private recordSize = 13

// Address zero means an inline/staged value or a private node. Branch keys
// are the exact minima of their children, including the leftmost one.
type private Entry = { Key: byte[]; Address: int64; Length: int; Data: byte[]; Child: Node option }
and private Node = { Level: int; Entries: Entry[]; Born: int64 }
type private Page = { Address: int64; Born: int64; Last: int64 }
type private Pin = { Generation: int64; Deferred: ResizeArray<Page>; mutable Live: bool }
type private MapChunk = { Number: int64; Bits: byte[]; Next: MapChunk option }
// Growable sparse map from page address to a number; absent means zero.
type private Cell = { Slot: int64; mutable Tally: int64; After: Cell option }
type private Tallies = { mutable Cells: Cell option[]; mutable Filled: int }
// Catalog record: root address (8), level (4), writable (1).
type private RootRecord = { Top: int64; Depth: int; Writes: bool }
// FreshTree is a named root which does not exist until its transaction commits.
type private Target = PrimaryTree | NamedTree of byte[] | FreshTree of byte[] | CatalogTree
type Database = private {
    Cap: BlockClient.Device
    Capacity: int64
    Writable: bool
    Maps: MapChunk option[]
    // Incoming references beyond the first, for pages which have several.
    Shared: Tallies
    mutable Free: int64
    mutable Hint: int64
    mutable Generation: int64
    mutable Root: int64
    mutable Level: int
    mutable CatalogRoot: int64
    mutable CatalogLevel: int
    mutable Writer: bool
    mutable Poisoned: bool
    mutable NeedsFence: bool
    Readers: ResizeArray<Pin>
}
type Transaction = private {
    Db: Database
    Snapshot: Pin
    Write: bool
    Target: Target
    mutable Base: int64
    mutable BaseLevel: int
    // Selects the page kind while this transaction visits the catalog.
    mutable InCatalog: bool
    // Pending catalog edit: a name and its new record, or None to drop it.
    mutable Naming: (byte[] * byte[] option) option
    // Changes to Database.Shared which take effect only on publication.
    Delta: Tallies
    mutable Root: Node option
    mutable Failure: ErrorCode option
    mutable Scanning: bool
    Retired: ResizeArray<Page>
    Allocated: ResizeArray<int64>
}

let private crcTable =
    Array.init 256 (fun i ->
        let mutable c = uint32 i
        for _ = 1 to 8 do
            c <- (c >>> 1) ^^^ (if c &&& 1u = 0u then 0u else 0xedb88320u)
        c)

let private checksum (b: byte[]) =
    let mutable c = 0xffffffffu
    for i = 4 to size - 1 do c <- (c >>> 8) ^^^ crcTable.[int ((c ^^^ uint32 b.[i]) &&& 255u)]
    int (~~~c)

let private u16 (b: byte[]) i = int b.[i] ||| (int b.[i+1] <<< 8)
let private i32 b i = u16 b i ||| (u16 b (i+2) <<< 16)
let private i64 b i = (int64 (i32 b (i+4)) <<< 32) ||| (int64 (i32 b i) &&& 0xffffffffL)
let private w16 (b: byte[]) i (n: int) =
    b.[i] <- byte (n &&& 255)
    b.[i+1] <- byte ((n >>> 8) &&& 255)
let private w32 b i n =
    w16 b i n
    w16 b (i+2) (n >>> 16)
let private w64 b i (n: int64) =
    w32 b i (int n)
    w32 b (i+4) (int (n >>> 32))

let private compareBytes (a: byte[]) (b: byte[]) =
    let mutable i = 0
    let n = min a.Length b.Length
    while i < n && a.[i] = b.[i] do i <- i + 1
    if i = n then a.Length - b.Length else int a.[i] - int b.[i]

let private newTallies () = { Cells = Array.create 16 None; Filled = 0 }
let private findCell (m: Tallies) (slot: int64) =
    let mutable cell = m.Cells.[int (slot &&& int64 (m.Cells.Length-1))]
    while cell.IsSome && cell.Value.Slot <> slot do cell <- cell.Value.After
    cell
let private tally m slot =
    match findCell m slot with
    | Some c -> c.Tally
    | None -> 0L

let private insertCell (cells: Cell option[]) slot amount =
    let i = int (slot &&& int64 (cells.Length-1))
    cells.[i] <- Some { Slot = slot; Tally = amount; After = cells.[i] }

let private eachTally (m: Tallies) (action: int64 -> int64 -> unit) =
    for i = 0 to m.Cells.Length-1 do
        let mutable cell = m.Cells.[i]
        while cell.IsSome do
            if cell.Value.Tally <> 0L then action cell.Value.Slot cell.Value.Tally
            cell <- cell.Value.After

let private addTally (m: Tallies) slot amount =
    match findCell m slot with
    | Some c -> c.Tally <- c.Tally + amount
    | None ->
        if m.Filled >= m.Cells.Length then
            // Drop zeroed cells, and grow only if the rest need the room.
            let mutable live = 0
            eachTally m (fun _ _ -> live <- live + 1)
            let cells = Array.create (if live > m.Cells.Length/2 then m.Cells.Length*2 else m.Cells.Length) None
            eachTally m (fun a n -> insertCell cells a n)
            m.Cells <- cells
            m.Filled <- live
        insertCell m.Cells slot amount
        m.Filled <- m.Filled + 1

// A native provider owns its heap. Hosted callers can also enter from
// different threads; synchronize publication, pin registration and device
// access, never application code or the lifetime of a read transaction.
let private synchronized (db: Database) action =
#if RBT
    action ()
#else
    lock db action
#endif

let private fail tx e = if tx.Failure.IsNone then tx.Failure <- Some e
let private valid db addr = addr >= 2L && addr < db.Capacity

// Sparse one-bit-per-page map. A large grant with a small database does not
// require an allocation proportional to the declared capacity.
let private bits db (addr: int64) =
    let number = addr >>> 15
    let bucket = int (number &&& 255L)
    let mutable chunk = db.Maps.[bucket]
    while chunk.IsSome && chunk.Value.Number <> number do chunk <- chunk.Value.Next
    match chunk with
    | Some c -> c.Bits
    | None ->
        let a = Array.zeroCreate<byte> 4096
        db.Maps.[bucket] <- Some { Number = number; Bits = a; Next = db.Maps.[bucket] }
        a

let private mark db addr used =
    let a = bits db addr
    let index = int ((addr >>> 3) &&& 4095L)
    let mask = 1 <<< int (addr &&& 7L)
    let old = int a.[index]
    a.[index] <- byte (if used then old ||| mask else old &&& (~~~mask))
    let was = old &&& mask <> 0
    if was <> used then db.Free <- db.Free + (if used then -1L else 1L)
    was

let private allocate tx =
    let db = tx.Db
    let start = db.Hint
    let mutable id = 0L
    while id = 0L && tx.Failure.IsNone do
        let a = db.Hint
        db.Hint <- if a + 1L = db.Capacity then 2L else a + 1L
        if not (mark db a true) then
            id <- a
            tx.Allocated.Add a
        elif db.Hint = start then fail tx Full
    id

let private writePage (cap: BlockClient.Device) addr generation kind count link b =
    w32 b 4 magic
    w64 b 8 addr
    w64 b 16 generation
    w32 b 24 kind
    w32 b 28 count
    w64 b 32 link
    w32 b 0 (checksum b)
    cap.Write addr b

let private store tx kind count link b =
    let addr = allocate tx
    if addr <> 0L then
        match writePage tx.Db.Cap addr (tx.Db.Generation + 1L) kind count link b with
        | Error e -> fail tx (Storage e)
        | _ -> ()
    addr

let private checkedPage b addr =
    i32 b 4 = magic && i64 b 8 = addr && i64 b 16 > 0L && i32 b 0 = checksum b

let private readPage tx addr level (b: byte[]) =
    if not (valid tx.Db addr) then fail tx Corrupt
    if tx.Failure.IsNone then
        match synchronized tx.Db (fun () -> tx.Db.Cap.Read addr b) with
        | Error e -> fail tx (Storage e)
        | Ok () ->
            if not (checkedPage b addr) || i64 b 16 > tx.Snapshot.Generation || i32 b 24 <> level then fail tx Corrupt

let private privateNode level entries = { Level = level; Entries = entries; Born = 0L }
let private blank level = privateNode level [||]
let private retirePage tx addr born =
    tx.Retired.Add { Address = addr; Born = born; Last = tx.Snapshot.Generation }

let private retain tx addr = addTally tx.Delta addr 1L
// Give up one incoming reference; true if it was the last. Counts settle
// before publication, so every page read this may require can still fail.
let private surrender tx addr =
    let last = tally tx.Db.Shared addr + tally tx.Delta addr = 0L
    if not last then addTally tx.Delta addr (-1L)
    last

// Turn one reference to a page into a private copy. An exclusive page hands
// its outgoing references to the copy; a shared page keeps its own, so each
// child gains one and becomes the new boundary of sharing.
let private takeNode tx addr (node: Node) =
    if surrender tx addr then retirePage tx addr node.Born
    else
        for i = 0 to node.Entries.Length-1 do
            if node.Entries.[i].Address <> 0L then retain tx node.Entries.[i].Address

let private encodeRecord top depth writes =
    let b = Array.zeroCreate<byte> recordSize
    w64 b 0 top
    w32 b 8 depth
    b.[12] <- if writes then 1uy else 0uy
    b
let private decodeRecord (b: byte[]) = { Top = i64 b 0; Depth = i32 b 8; Writes = b.[12] = 1uy }
let private recordValid db (b: byte[]) =
    b.Length = recordSize && b.[12] <= 1uy &&
    (let r = decodeRecord b
     if r.Top = 0L then r.Depth = 0 else valid db r.Top && r.Depth >= 0 && r.Depth <= maxLevel)

// Catalog pages have their own kinds, so no data root can ever adopt one.
let private nodeKind tx level = if tx.InCatalog then -3 - level else level

let private readNode tx addr level take =
    let b = Array.zeroCreate<byte> size
    readPage tx addr (nodeKind tx level) b
    let n = i32 b 28
    if n <= 0 || n > payload / 15 || i64 b 32 <> 0L then fail tx Corrupt
    if tx.Failure.IsSome then blank level
    else
        let entries = Array.zeroCreate<Entry> n
        let mutable i = 0
        let mutable at = header
        while i < n && tx.Failure.IsNone do
            if at > size - 14 then fail tx Corrupt
            else
                let k = u16 b at
                let len = i32 b (at+2)
                let a = i64 b (at+6)
                at <- at + 14
                let bytes = if a = 0L then len else 0
                if k < 1 || k > maxKey || len < 0 || bytes > inlineLimit || at + k + bytes > size ||
                   (a <> 0L && not (valid tx.Db a)) ||
                   (level > 0 && (len <> 0 || a = 0L)) || (level = 0 && a <> 0L && len <= inlineLimit) then fail tx Corrupt
                else
                    let key = Array.sub b at k
                    if i > 0 && compareBytes entries.[i-1].Key key >= 0 then fail tx Corrupt
                    entries.[i] <- { Key = key; Address = a; Length = len; Data = Array.sub b (at+k) bytes; Child = None }
                    if tx.InCatalog && level = 0 && not (recordValid tx.Db entries.[i].Data) then fail tx Corrupt
                    at <- at + k + bytes
                    i <- i + 1
        if tx.Failure.IsSome then blank level
        else
            let node = { Level = level; Entries = entries; Born = i64 b 16 }
            if take then takeNode tx addr node
            node

let private child tx level (entry: Entry) take =
    match entry.Child with
    | Some node -> node
    | None -> readNode tx entry.Address (level-1) take

// A single scratch buffer suffices for arbitrarily long overflow chains.
let private walkBlob tx (e: Entry) (dst: byte[] option) audit retire =
    let b = Array.zeroCreate<byte> size
    let mutable a = e.Address
    let mutable off = 0
    while off < e.Length && tx.Failure.IsNone do
        let n = min payload (e.Length - off)
        readPage tx a overflow b
        if i32 b 28 <> n || (audit && tx.Failure.IsNone && mark tx.Db a true) then fail tx Corrupt
        if tx.Failure.IsNone then
            if retire then retirePage tx a (i64 b 16)
            match dst with
            | Some bytes -> Array.blit b header bytes off n
            | None -> ()
            a <- i64 b 32
            off <- off + n
    if a <> 0L then fail tx Corrupt

let private value tx (e: Entry) =
    if e.Address = 0L then Array.copy e.Data
    else
        let data = Array.zeroCreate<byte> e.Length
        walkBlob tx e (Some data) false false
        data

// Only the head of an overflow chain can have several references.
let private releaseBlob tx (e: Entry) =
    if surrender tx e.Address then walkBlob tx e None false true

let rec private releaseTree tx addr level =
    if tx.Failure.IsNone && surrender tx addr then
        let node = readNode tx addr level false
        if tx.Failure.IsNone then
            retirePage tx addr node.Born
            for i = 0 to node.Entries.Length-1 do
                let e = node.Entries.[i]
                if level > 0 then releaseTree tx e.Address (level-1)
                elif e.Address <> 0L && tx.Failure.IsNone then releaseBlob tx e

// Mount descends into each page once and counts later references to it.
// Heads remembers the first leaf referring to each overflow chain.
type private Audit = {
    Sharing: bool
    Heads: Tallies
    Found: ResizeArray<RootRecord>
    mutable LeafAddress: int64
    mutable Leaf: Entry[]
}

// Keys are unique within a root. Requiring every reference to a chain to use
// the same key therefore rules out a duplicate inside any single root.
let private auditBlob tx (audit: Audit) leaf (e: Entry) =
    let first = tally audit.Heads e.Address
    if first = 0L then
        // Fails if the page already serves as anything but a chain head.
        walkBlob tx e None true false
        if audit.Sharing then addTally audit.Heads e.Address leaf
    else
        if audit.LeafAddress <> first then
            audit.Leaf <- (readNode tx first 0 false).Entries
            audit.LeafAddress <- first
        let mutable i = 0
        while i < audit.Leaf.Length && audit.Leaf.[i].Address <> e.Address do i <- i+1
        if i = audit.Leaf.Length || audit.Leaf.[i].Length <> e.Length || compareBytes audit.Leaf.[i].Key e.Key <> 0 then
            fail tx Corrupt
        else addTally tx.Db.Shared e.Address 1L

let rec private auditNode tx (audit: Audit) addr level lower upper =
    if not (valid tx.Db addr) then fail tx Corrupt
    if tx.Failure.IsNone then
        let seen = mark tx.Db addr true
        if seen && (tx.InCatalog || not audit.Sharing) then fail tx Corrupt
        let node = readNode tx addr level false
        let entries = node.Entries
        if entries.Length > 0 then
            match lower with
            | Some key when compareBytes key entries.[0].Key <> 0 -> fail tx Corrupt
            | _ -> ()
            match upper with
            | Some key when compareBytes entries.[entries.Length-1].Key key >= 0 -> fail tx Corrupt
            | _ -> ()
            if seen then
                // The subtree is sound, but this parent may bound it more
                // tightly. Checking its last key keeps sibling ranges
                // disjoint, so one root cannot reach any page twice.
                addTally tx.Db.Shared addr 1L
                match upper with
                | None -> ()
                | Some key ->
                    let mutable last = node
                    while last.Level > 0 && tx.Failure.IsNone do
                        last <- child tx last.Level last.Entries.[last.Entries.Length-1] false
                    if tx.Failure.IsNone && compareBytes last.Entries.[last.Entries.Length-1].Key key >= 0 then fail tx Corrupt
            else
                for i = 0 to entries.Length - 1 do
                    let e = entries.[i]
                    if tx.Failure.IsSome then ()
                    elif level > 0 then
                        let bound = if i+1 < entries.Length then Some entries.[i+1].Key else upper
                        auditNode tx audit e.Address (level-1) (Some e.Key) bound
                    elif tx.InCatalog then audit.Found.Add (decodeRecord e.Data)
                    elif e.Address <> 0L then auditBlob tx audit addr e

let private transaction (db: Database) write target =
    let pin = { Generation = db.Generation; Deferred = ResizeArray<Page>(); Live = true }
    { Db = db; Snapshot = pin; Write = write; Failure = None; Scanning = false; Root = None
      Target = target; Base = db.Root; BaseLevel = db.Level; InCatalog = false; Naming = None; Delta = newTallies ()
      Allocated = ResizeArray<int64>(); Retired = ResizeArray<Page>() }

let private mount (cap: BlockClient.Device) create =
    if not (cap.IsLive ()) then Error (Storage BlockClient.Revoked)
    else
        let capacity = cap.Capacity
        let writable = cap.Writable
        if cap.BlockSize <> size || capacity < 4L then Error Invalid
        elif create && not writable then Error ReadOnly
        else
            let db = { Cap = cap; Capacity = capacity; Writable = writable; Maps = Array.create 256 None
                       Shared = newTallies (); Free = capacity - 2L; CatalogRoot = 0L; CatalogLevel = 0
                       Hint = 2L; Generation = 0L; Root = 0L; Level = 0; Writer = false; Poisoned = false
                       NeedsFence = not create; Readers = ResizeArray<Pin>() }
            let b = Array.zeroCreate<byte> size
            let mutable problem = None
            let mutable blankSlots = true
            for slot = 0 to 1 do
                let id = int64 slot
                match cap.Read id b with
                | Error e -> problem <- Some (Storage e)
                | Ok () ->
                    if blankSlots && Array.exists (fun x -> x <> 0uy) b then blankSlots <- false
                    if not create && checkedPage b id && i32 b 24 = super then
                        let generation = i64 b 16
                        let named = i32 b 28 &&& catalogFlag <> 0
                        let level = i32 b 28 &&& (~~~catalogFlag)
                        let catalog = if named then i64 b 48 else 0L
                        let catalogLevel = if named then i32 b 56 else 0
                        if named && (not (valid db catalog) || catalogLevel < 0 || catalogLevel > maxLevel) then problem <- Some Corrupt
                        elif (generation &&& 1L) = id || level < 0 || level > maxLevel || i64 b 40 > capacity || i64 b 40 < 4L then problem <- Some Corrupt
                        elif generation > db.Generation then
                            db.Generation <- generation
                            db.Root <- i64 b 32
                            db.Level <- level
                            db.CatalogRoot <- catalog
                            db.CatalogLevel <- catalogLevel
            match problem with
            | Some e -> Error e
            | None when create && not blankSlots -> Error Conflict
            | None when not create && blankSlots -> Ok None
            | None when create ->
                db.Generation <- 1L
                w64 b 40 capacity
                match writePage cap 0L 1L super 0 0L b with
                | Error _ -> Error Uncertain
                | _ -> match cap.Flush () with Ok () -> Ok (Some db) | _ -> Error Uncertain
            | None when db.Generation = 0L || (db.Root = 0L && db.Level <> 0) -> Error Corrupt
            | None ->
                let tx = transaction db false PrimaryTree
                let audit = { Sharing = db.CatalogRoot <> 0L; Heads = newTallies (); Found = ResizeArray<RootRecord>()
                              LeafAddress = 0L; Leaf = [||] }
                if audit.Sharing then
                    tx.InCatalog <- true
                    auditNode tx audit db.CatalogRoot db.CatalogLevel None None
                    tx.InCatalog <- false
                if db.Root <> 0L then auditNode tx audit db.Root db.Level None None
                for i = 0 to audit.Found.Count-1 do
                    let r = audit.Found.[i]
                    if r.Top <> 0L && tx.Failure.IsNone then auditNode tx audit r.Top r.Depth None None
                match tx.Failure with Some e -> Error e | None -> Ok (Some db)

// Only two completely blank superblock slots designate an unused volume.
let tryOpenVolume cap = mount cap false
let private requireVolume result =
    match result with
    | Ok (Some db) -> Ok db
    | Ok None -> Error Corrupt
    | Error e -> Error e

let format cap = requireVolume (mount cap true)
let openVolume cap = requireVolume (tryOpenVolume cap)

// Usable and free pages. The two superblock slots are not usable. Pages which
// an open writer has allocated or a reader still pins do not count as free.
let space (db: Database) : Result<int64 * int64, ErrorCode> =
    synchronized db (fun () ->
        if db.Poisoned then Error Uncertain
        elif not (db.Cap.IsLive ()) then Error (Storage BlockClient.Revoked)
        else Ok (db.Capacity - 2L, db.Free))

let private search (entries: Entry[]) key =
    let mutable lo = 0
    let mutable hi = entries.Length
    while lo < hi do
        let m = lo + (hi-lo)/2
        if compareBytes entries.[m].Key key < 0 then lo <- m+1 else hi <- m
    lo

let private branch entries key =
    let i = search entries key
    if i < entries.Length && compareBytes entries.[i].Key key = 0 then i else max 0 (i-1)

let private keyValid (key: byte[]) = key.Length > 0 && key.Length <= maxKey

let private find tx (top: Node) key =
    let mutable node = top
    while node.Level > 0 && tx.Failure.IsNone do
        node <- child tx node.Level node.Entries.[branch node.Entries key] false
    let i = search node.Entries key
    if i = node.Entries.Length || compareBytes node.Entries.[i].Key key <> 0 then None
    else Some node.Entries.[i]

let private catalogNode tx take =
    if tx.Db.CatalogRoot = 0L then blank 0 else readNode tx tx.Db.CatalogRoot tx.Db.CatalogLevel take

let private findRoot tx name =
    tx.InCatalog <- true
    let entry = find tx (catalogNode tx false) name
    tx.InCatalog <- false
    match entry with
    | Some e when tx.Failure.IsNone -> Some (decodeRecord e.Data)
    | _ -> None

let private start (db: Database) write target =
    if db.Poisoned then Error Uncertain
    elif not (db.Cap.IsLive ()) then Error (Storage BlockClient.Revoked)
    elif write && not db.Writable then Error ReadOnly
    elif write && db.Writer then Error Busy
    else
        let tx = transaction db write target
        if write then db.Writer <- true else db.Readers.Add tx.Snapshot
        match target with
        | PrimaryTree -> ()
        | CatalogTree ->
            tx.InCatalog <- true
            tx.Base <- db.CatalogRoot
            tx.BaseLevel <- db.CatalogLevel
        | NamedTree name ->
            match findRoot tx name with
            | None -> fail tx Invalid
            | Some r when write && not r.Writes -> fail tx ReadOnly
            | Some r ->
                tx.Base <- r.Top
                tx.BaseLevel <- r.Depth
        | FreshTree name ->
            tx.Base <- 0L
            tx.BaseLevel <- 0
            if not (keyValid name) then fail tx Invalid
            elif (findRoot tx name).IsSome then fail tx Conflict
            // A staged tree makes commit publish the name even without edits.
            else tx.Root <- Some (blank 0)
        // Pin the root address in the transaction even when another writer
        // publishes before this reader issues its first lookup.
        if not write && tx.Failure.IsNone then
            tx.Root <- Some (if tx.Base = 0L then blank 0 else readNode tx tx.Base tx.BaseLevel false)
        match tx.Failure with
        | None -> Ok tx
        | Some e ->
            tx.Snapshot.Live <- false
            if write then db.Writer <- false else db.Readers.RemoveAt(db.Readers.Count-1)
            Error e

let beginRead db = synchronized db (fun () -> start db false PrimaryTree)
let beginWrite db = synchronized db (fun () -> start db true PrimaryTree)
// A missing name is Invalid. Writing a snapshot, rather than a branch, is ReadOnly.
let beginReadRoot db (name: byte[]) = synchronized db (fun () -> start db false (NamedTree (Array.copy name)))
let beginWriteRoot db (name: byte[]) = synchronized db (fun () -> start db true (NamedTree (Array.copy name)))
// Start a writable root which shares nothing. Its name and first contents are
// published together by commit; finish leaves no trace of it. A name in use is
// Conflict, an unusable one Invalid.
let beginCreateRoot db (name: byte[]) = synchronized db (fun () -> start db true (FreshTree (Array.copy name)))

let private release db (p: Page) =
    let mutable i = 0
    while i < db.Readers.Count && db.Readers.[i].Generation < p.Born do i <- i + 1
    if i < db.Readers.Count && db.Readers.[i].Generation <= p.Last then db.Readers.[i].Deferred.Add p
    else mark db p.Address false |> ignore

let private closeTransaction tx =
    if tx.Snapshot.Live then
        let db = tx.Db
        tx.Snapshot.Live <- false
        tx.Root <- None
        if tx.Write then
            for i = 0 to tx.Allocated.Count-1 do mark db tx.Allocated.[i] false |> ignore
            db.Writer <- false
        else
            let mutable i = 0
            while i < db.Readers.Count && db.Readers.[i].Live do i <- i+1
            db.Readers.RemoveAt i
            let deferred = tx.Snapshot.Deferred
            // Readers newer than the page's retirement cannot keep it alive.
            for j = 0 to deferred.Count-1 do release db deferred.[j]
            deferred.Clear ()

let finish tx = synchronized tx.Db (fun () -> closeTransaction tx)

let private check tx write =
    if not tx.Snapshot.Live then Some Closed
    elif tx.Failure.IsSome then tx.Failure
    elif tx.Db.Poisoned then Some Uncertain
    elif not (tx.Db.Cap.IsLive ()) then Some (Storage BlockClient.Revoked)
    elif write && not tx.Write then Some ReadOnly
    elif write && tx.Scanning then Some Busy
    else None

// Lets consumers test liveness, and with write also permission and scanning,
// without touching the tree or failing the transaction.
let checkTransaction tx (write: bool) : Result<unit, ErrorCode> =
    match check tx write with Some e -> Error e | None -> Ok ()

let cancel tx e: Result<unit, ErrorCode> =
    if tx.Write then fail tx e
    Error e

let private root tx take =
    match tx.Root with
    | Some node -> node
    | None -> if tx.Base = 0L then blank 0 else readNode tx tx.Base tx.BaseLevel take

let get tx key =
    match check tx false with
    | Some e -> Error e
    | None when not (keyValid key) -> Error Invalid
    | None ->
        let result =
            match find tx (root tx false) key with
            | Some e when tx.Failure.IsNone -> Some (value tx e)
            | _ -> None
        match tx.Failure with Some e -> Error e | None -> Ok result

// Visit leaf entries in key order, until the visitor returns false.
let private traverse tx lower upper (visit: Entry -> bool) : Result<unit, ErrorCode> =
    match check tx false with
    | Some e -> Error e
    | None when tx.Scanning -> Error Busy
    | None ->
        tx.Scanning <- true
        let mutable more = true
        let rec walk (node: Node) =
            let es = node.Entries
            let mutable i = if node.Level = 0 then search es lower else branch es lower
            while more && i < es.Length && tx.Failure.IsNone && tx.Snapshot.Live && tx.Db.Cap.IsLive () do
                let e = es.[i]
                match upper with
                | Some bound when compareBytes e.Key bound >= 0 -> more <- false
                | _ when node.Level > 0 -> walk (child tx node.Level e false)
                | _ -> more <- visit e
                i <- i+1
        walk (root tx false)
        tx.Scanning <- false
        match check tx false with Some e -> Error e | None -> Ok ()

let scan tx lower upper (visit: byte[] -> byte[] -> bool) : Result<unit, ErrorCode> =
    traverse tx lower upper (fun e ->
        let data = value tx e
        tx.Failure.IsNone && visit (Array.copy e.Key) data)

// Like scan, but passes the length of each value. Reads no overflow pages.
let scanLengths tx lower upper (visit: byte[] -> int -> bool) : Result<unit, ErrorCode> =
    traverse tx lower upper (fun e -> visit (Array.copy e.Key) e.Length)

let private entrySize (e: Entry) = 14 + e.Key.Length + (if e.Length <= inlineLimit then e.Length else 0)
let private nodeSize (entries: Entry[]) =
    let mutable n = 0
    for i = 0 to entries.Length-1 do n <- n + entrySize entries.[i]
    n

let private replace (entries: Entry[]) i count (items: Entry[]) =
    let next = Array.zeroCreate<Entry> (entries.Length - count + items.Length)
    Array.blit entries 0 next 0 i
    Array.blit items 0 next i items.Length
    Array.blit entries (i+count) next (i+items.Length) (entries.Length-i-count)
    next

let private link (node: Node) =
    { Key = node.Entries.[0].Key; Address = 0L; Length = 0; Data = [||]; Child = Some node }

let private split level entries =
    let total = nodeSize entries
    if total <= payload then [| privateNode level entries |]
    else
        // Even the largest inline record is less than half a page. Pick a
        // byte boundary which leaves both halves representable.
        let mutable n = 0
        let mutable i = 0
        while n < total/2 && n + entrySize entries.[i] <= payload do
            n <- n + entrySize entries.[i]
            i <- i+1
        [| privateNode level (Array.sub entries 0 i)
           privateNode level (Array.sub entries i (entries.Length-i)) |]

let rec private edit tx (node: Node) key (data: byte[] option) =
    let es = node.Entries
    if tx.Failure.IsSome then [||]
    elif node.Level = 0 then
        let i = search es key
        let found = i < es.Length && compareBytes es.[i].Key key = 0
        if found && es.[i].Address <> 0L then releaseBlob tx es.[i]
        match data with
        | None -> if found then split 0 (replace es i 1 [||]) else [| node |]
        | Some bytes ->
            let e = { Key = Array.copy key; Address = 0L; Length = bytes.Length; Data = Array.copy bytes; Child = None }
            split 0 (replace es i (if found then 1 else 0) [| e |])
    else
        let i = branch es key
        let pages = edit tx (child tx node.Level es.[i] true) key data
        if tx.Failure.IsSome then [||]
        elif pages.[0].Entries.Length = 0 then split node.Level (replace es i 1 [||])
        elif data.IsNone && es.Length > 1 && pages.Length = 1 && nodeSize pages.[0].Entries < payload/2 then
            let j = if i > 0 then i-1 else i+1
            let other = child tx node.Level es.[j] false
            if nodeSize pages.[0].Entries + nodeSize other.Entries <= payload then
                if es.[j].Address <> 0L then takeNode tx es.[j].Address other
                let pair = if i < j then Array.append pages.[0].Entries other.Entries else Array.append other.Entries pages.[0].Entries
                let merged = link (privateNode (node.Level-1) pair)
                split node.Level (replace es (min i j) 2 [|merged|])
            else split node.Level (replace es i 1 [|link pages.[0]|])
        else split node.Level (replace es i 1 (Array.map link pages))

let private modify tx top key data =
    let pages = edit tx top key data
    if tx.Failure.IsSome then blank 0
    else
        let mutable node = if pages.Length = 1 then pages.[0] else privateNode (pages.[0].Level+1) (Array.map link pages)
        while node.Level > 0 && node.Entries.Length = 1 && tx.Failure.IsNone do
            node <- child tx node.Level node.Entries.[0] true
        if node.Entries.Length = 0 then blank 0 else node

let private change tx key data =
    match check tx true with
    | Some e -> cancel tx e
    | None when not (keyValid key) -> cancel tx Invalid
    | None ->
        let node = modify tx (root tx true) key data
        if tx.Failure.IsNone then tx.Root <- Some node
        match tx.Failure with Some e -> Error e | None -> Ok ()

let put tx key bytes = change tx key (Some bytes)
let remove tx key = change tx key None

let private storeBlob tx (bytes: byte[]) =
    let b = Array.zeroCreate<byte> size
    let mutable next = 0L
    let mutable off = ((bytes.Length-1)/payload)*payload
    while off >= 0 && tx.Failure.IsNone do
        let n = min payload (bytes.Length-off)
        Array.blit bytes off b header n
        next <- store tx overflow n next b
        off <- off-payload
    next

let rec private storeNode tx (node: Node) =
    if node.Entries.Length = 0 || tx.Failure.IsSome then 0L
    else
        let b = Array.zeroCreate<byte> size
        let mutable at = header
        for i = 0 to node.Entries.Length-1 do
            let e = node.Entries.[i]
            let addr =
                match e.Child with
                | Some sub -> storeNode tx sub
                | None when e.Address = 0L && e.Length > inlineLimit -> storeBlob tx e.Data
                | None -> e.Address
            w16 b at e.Key.Length
            w32 b (at+2) e.Length
            w64 b (at+6) addr
            Array.blit e.Key 0 b (at+14) e.Key.Length
            if node.Level = 0 && e.Length <= inlineLimit then Array.blit e.Data 0 b (at+14+e.Key.Length) e.Length
            at <- at + entrySize e
        store tx (nodeKind tx node.Level) node.Entries.Length 0L b

let private publish tx =
    let db = tx.Db
    // A warm remount after a failed final flush can see a newer root in
    // volatile cache. Fence it before overwriting any older root's pages.
    if db.NeedsFence then
        match db.Cap.Flush () with
        | Ok () -> db.NeedsFence <- false
        | Error e -> fail tx (Storage e)
    let mutable top = db.Root
    let mutable depth = db.Level
    let mutable naming = tx.Naming
    match tx.Root with
    | None -> ()
    | Some node ->
        let addr = storeNode tx node
        match tx.Target with
        | NamedTree name -> naming <- Some (name, Some (encodeRecord addr node.Level true))
        | FreshTree name -> naming <- Some (name, Some (encodeRecord addr node.Level true))
        | _ ->
            top <- addr
            depth <- node.Level
    let mutable catalog = db.CatalogRoot
    let mutable catalogLevel = db.CatalogLevel
    let mutable dropping = false
    match naming with
    | Some (name, record) when tx.Failure.IsNone ->
        dropping <- record.IsNone
        tx.InCatalog <- true
        let node = modify tx (catalogNode tx true) name record
        catalog <- storeNode tx node
        catalogLevel <- node.Level
        tx.InCatalog <- false
    | _ -> ()
    // Dropping a root rewrites one catalog path, splitting each node at most
    // once. Keep that much free so a full volume can still reclaim roots.
    if catalog <> 0L && not dropping && db.Free < int64 (2*catalogLevel + 3) then fail tx Full
    match tx.Failure with
    | Some e -> Error e
    | None ->
        match db.Cap.Flush () with
        | Error e -> Error (Storage e)
        | Ok () ->
            let b = Array.zeroCreate<byte> size
            let generation = db.Generation + 1L
            w64 b 40 db.Capacity
            if catalog <> 0L then
                w64 b 48 catalog
                w32 b 56 catalogLevel
            let levels = if catalog <> 0L then depth ||| catalogFlag else depth
            // From the first publication attempt onward the outcome can be
            // ambiguous. Do not reuse either generation until remount.
            let uncertain () =
                db.Poisoned <- true
                Error Uncertain
            match writePage db.Cap (db.Generation &&& 1L) generation super levels top b with
            | Error _ -> uncertain ()
            | Ok () ->
                match db.Cap.Flush () with
                | Error _ -> uncertain ()
                | Ok () ->
                    db.Generation <- generation
                    db.Level <- depth
                    db.Root <- top
                    db.CatalogRoot <- catalog
                    db.CatalogLevel <- catalogLevel
                    eachTally tx.Delta (fun addr n -> addTally db.Shared addr n)
                    tx.Allocated.Clear ()
                    for i = 0 to tx.Retired.Count-1 do release db tx.Retired.[i]
                    Ok ()

let commit tx =
    synchronized tx.Db (fun () ->
        let result =
            match check tx true with
            | Some e -> Error e
            | None when tx.Db.Generation = 0x7fffffffffffffffL -> Error Full
            | None -> if tx.Root.IsSome || tx.Naming.IsSome then publish tx else Ok ()
        closeTransaction tx
        result)

// Catalog changes are write transactions of their own: Busy while a writer is
// open, and either wholly published or, on any earlier failure, without effect.
let private administer db (prepare: Transaction -> unit) =
    match synchronized db (fun () -> start db true PrimaryTree) with
    | Error e -> Error e
    | Ok tx ->
        prepare tx
        commit tx

let private createRoot (db: Database) (source: byte[] option) (name: byte[]) writes =
    administer db (fun tx ->
        if not (keyValid name) then fail tx Invalid
        else
            let origin =
                match source with
                | None -> Some { Top = tx.Base; Depth = tx.BaseLevel; Writes = true }
                | Some key -> findRoot tx key
            match origin with
            | None -> fail tx Invalid
            | Some r ->
                if (findRoot tx name).IsSome then fail tx Conflict
                if r.Top <> 0L then retain tx r.Top
                tx.Naming <- Some (Array.copy name, Some (encodeRecord r.Top r.Depth writes)))

// Name the current state of a root, or of the primary when source is None.
// Constant work in the size of the data: the new root shares every page.
let createSnapshot db (source: byte[] option) (name: byte[]) : Result<unit, ErrorCode> = createRoot db source name false
let createBranch db (source: byte[] option) (name: byte[]) : Result<unit, ErrorCode> = createRoot db source name true

// Walks only the subtrees which no other root shares. Readers which pinned
// them keep their pages until finish.
let dropRoot db (name: byte[]) : Result<unit, ErrorCode> =
    administer db (fun tx ->
        match findRoot tx name with
        | None -> fail tx Invalid
        | Some r ->
            if r.Top <> 0L then releaseTree tx r.Top r.Depth
            tx.Naming <- Some (Array.copy name, None))

// Names in key order, each with whether it is a writable branch.
let listRoots db : Result<(byte[] * bool)[], ErrorCode> =
    match synchronized db (fun () -> start db false CatalogTree) with
    | Error e -> Error e
    | Ok tx ->
        let names = ResizeArray<byte[] * bool>()
        let result =
            scan tx [||] None (fun name record ->
                names.Add ((name, (decodeRecord record).Writes))
                true)
        finish tx
        match result with
        | Error e -> Error e
        | Ok () -> Ok (names.ToArray ())

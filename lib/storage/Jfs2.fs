module Jfs2

// JFS2, a journaled filesystem over any BlockClient.Device whose blocks are a
// multiple of 512 bytes. All disk addresses and file sizes are 64-bit. Object
// numbers are one-based offsets into a common pool: inodes, radix nodes,
// attributes and data compete for the same space. See scripts/storage/jfs2.py
// for the host encoder and independent ownership walk. Metadata ends with its
// physical sector at +496 and a CRC32 at +508. File leaves carry data CRCs
// separately.
//
// One owner serializes all calls on a volume. A successful change is already
// durable. A failed one changed nothing, except that `write` commits in parts
// and reports how many bytes are durable. If the outcome of publishing a
// transaction is unknown, the volume answers Uncertain until it is recovered
// again, which replays or discards the transaction.
//
//   sector 0            superblock
//   sectors 1..2        dual-slot redo headers (A/B with sequence/gen/CRC)
//   3 .. MapStart-1     redo entries, each a descriptor and a sector image
//   MapStart .. Pool-1  allocation maps of 3968 bits
//   Pool ..             object 1 (the root directory), object 2, ...

type ErrorCode =
    | Storage of BlockClient.BlockError
    | Invalid       // bad argument, name or object kind
    | NotFound
    | Exists
    | NotEmpty
    | Corrupt
    | Journal       // the redo log is damaged or could not be replayed
    | Full          // no free object, redo entry or attribute space
    | NoMemory      // refused by the owner's memory policy
    | ReadOnly
    | Busy          // called from one of the volume's own callbacks
    | Closed        // closed, or not in the state this operation needs
    | Uncertain
    | Transfer      // a Source or Sink refused

[<Literal>]
let SectorBytes = 512
[<Literal>]
let FileKind = 1
[<Literal>]
let DirectoryKind = 2
[<Literal>]
let RootId = 1L

let private superMagic = 0x4A465332
let private logMagic = 0x4A4C4732
let private redoMagic = 0x4A445332
let private inodeMagic = 0x494E4F32
let private indexMagic = 0x49445832
let private attrMagic = 0x58415432

let private maxInt64 = 0x7FFFFFFFFFFFFFFFL
let private mapBytes = 496
let private mapBits = 3968
let private cacheLines = 64
let private bucketCount = 512
// Heap cost of one staged sector, rounded up.
let private stagedBytes = 640L

/// `Size` is a file's length in bytes or a directory's number of entries.
type Stat = { Kind: int; Size: int64; Parent: int64 }
type Entry = { Id: int64; Info: Stat; Name: byte[] }
/// Pass `Next` as the cookie of the following call; 0 = no more entries.
type Listing = { Parent: int64; Entries: ResizeArray<Entry>; Next: int64 }
/// Count records of [key length: u8][value length: u8][key][value].
type Attributes = { Count: int; Packed: byte[] }

/// Optional path for whole sectors between the medium and the caller's memory.
/// `Sectors first count position` must address the same medium as the Device, in
/// 512-byte sectors, and be covered by its Flush. Positions are multiples of 512
/// bytes from the start of the transfer. `Checksum` is the CRC32 of the 512 bytes
/// now at a position: the volume still verifies or records every sector.
type Direct = {
    Sectors: int64 -> int -> int64 -> bool
    Checksum: int64 -> int
}

/// Both receive [position, buffer, offset, count] and return false to refuse.
/// They must neither raise, keep the buffer nor call the volume.
type Sink = { Put: int64 -> byte[] -> int -> int -> bool; Fill: Direct option }
type Source = { Get: int64 -> byte[] -> int -> int -> bool; Drain: Direct option }

let private withinArray (bytes: byte[]) (at: int64) count =
    at >= 0L && count >= 0 && at <= int64 bytes.Length - int64 count

let toArray (bytes: byte[]) : Sink =
    { Put = fun at src offset count ->
        if withinArray bytes at count then
            Array.blit src offset bytes (int at) count
            true
        else false
      Fill = None }

let ofArray (bytes: byte[]) : Source =
    { Get = fun at dst offset count ->
        if withinArray bytes at count then
            Array.blit bytes (int at) dst offset count
            true
        else false
      Drain = None }

// A staged sector is hash indexed and also linked in publication order. Raw
// ones hold file data or a replayed image, and are never viewed as metadata.
type private Staged = {
    Sector: int64
    mutable Raw: bool
    Image: byte[]
    Chain: Staged option
    mutable Later: Staged option
}

// Mount-local identity of one object that somebody has observed. All observers
// of an object share it. Removing the object detaches it for good, so a reused
// id gets a new one. Every first observation and every change takes a new value
// of `Volume.Serial`, so a Revision or Location identifies one state of one
// object. The journal's Sequence would not: it stands still between commits.
type private Watch = {
    Object: int64
    mutable Revision: int64     // contents, length and attributes
    mutable Location: int64     // parent and name
    mutable Attached: bool
    mutable Peer: Watch option
}

type Volume = private {
    Device: BlockClient.Device
    PerBlock: int
    Block: byte[]               // read-modify-write of larger device blocks
    Room: int64 -> bool
    Crc: uint32[]
    Total: int64
    Maps: int64
    Capacity: int64
    MapStart: int64
    Pool: int64
    Limit: int64
    Cache: byte[][]             // clean metadata, never modified in place
    Tags: int64[]
    Buckets: Staged option[]
    Watches: Watch option[]     // by object number; outlives operations
    Blank:byte[]               // what a failed view returns
    Work: byte[]                // superblock, redo header and descriptors
    Packed: byte[]
    Data: byte[]
    mutable Opened: bool
    mutable Ready: bool
    mutable Running: bool
    mutable Poisoned: bool
    mutable Failure: ErrorCode option
    mutable Sequence: int64
    mutable HeaderGen: int64    // monotonic dual-slot redo header generation
    mutable Serial: int64       // last one given to a watch; never repeats in a mount
    mutable Hint: int64
    mutable First: Staged option
    mutable Last: Staged option
    mutable Pending: int64
}

/// Accept any amount of memory. See `recover`.
let anyRoom (_: int64) = true

// ---- bytes ------------------------------------------------------------------

let private u16 (b: byte[]) i = int b.[i] ||| (int b.[i + 1] <<< 8)
let private i32 (b: byte[]) i = u16 b i ||| (u16 b (i + 2) <<< 16)
let private i64 (b: byte[]) i = (int64 (i32 b (i + 4)) <<< 32) ||| (int64 (i32 b i) &&& 0xFFFFFFFFL)
let private w16 (b: byte[]) i (n: int) =
    b.[i] <- byte (n &&& 255)
    b.[i + 1] <- byte ((n >>> 8) &&& 255)
let private w32 (b: byte[]) i (n: int) =
    w16 b i n
    w16 b (i + 2) (n >>> 16)
let private w64 (b: byte[]) i (n: int64) =
    w32 b i (int n)
    w32 b (i + 4) (int (n >>> 32))

let private clear (b: byte[]) first count =
    for i = first to first + count - 1 do b.[i] <- 0uy

let private same (a: byte[]) at (b: byte[]) start count =
    let mutable i = 0
    while i < count && a.[at + i] = b.[start + i] do i <- i + 1
    i = count

let private allZero (b: byte[]) =
    let mutable i = 0
    while i < b.Length && b.[i] = 0uy do i <- i + 1
    i = b.Length

let private newSector () = Array.zeroCreate<byte> SectorBytes

let private checksum (v: Volume) (b: byte[]) first count =
    let table = v.Crc
    let mutable c = 0xffffffffu
    for i = first to first + count - 1 do
        c <- (c >>> 8) ^^^ table.[int ((c ^^^ uint32 b.[i]) &&& 255u)]
    int (~~~c)

let private seal (v: Volume) (sector: int64) (b: byte[]) =
    w64 b 496 sector
    w32 b 508 (checksum v b 0 508)

let private sealedAt (v: Volume) (sector: int64) (b: byte[]) =
    i64 b 496 = sector && i32 b 508 = checksum v b 0 508

let private dotName (name: byte[]) =
    if name.Length < 1 || name.Length > 2 || name.[0] <> 46uy then 0
    elif name.Length = 1 || name.[1] = 46uy then name.Length
    else 0

/// 1 to 255 bytes without NUL or '/', and neither "." nor "..".
let validName (name: byte[]) =
    if isNull name || name.Length < 1 || name.Length > 255 || dotName name <> 0 then false
    else
        let mutable i = 0
        while i < name.Length && name.[i] <> 0uy && name.[i] <> 47uy do i <- i + 1
        i = name.Length

// ---- failure and device access ----------------------------------------------

// The first failure of an operation wins. Everything after it only unwinds.
let private healthy (v: Volume) = v.Failure.IsNone
let private fail (v: Volume) code = if v.Failure.IsNone then v.Failure <- Some code
let private failView (v: Volume) code =
    fail v code
    v.Blank
let private reason (v: Volume) =
    match v.Failure with
    | Some e -> e
    | None -> Corrupt

let private accept (v: Volume) (result: Result<unit, BlockClient.BlockError>) =
    match result with
    | Ok () -> true
    | Error e ->
        fail v (Storage e)
        false

let private readSector (v: Volume) (sector: int64) (dst: byte[]) =
    if v.PerBlock = 1 then accept v (v.Device.Read sector dst)
    else
        let block = sector / int64 v.PerBlock
        if accept v (v.Device.Read block v.Block) then
            Array.blit v.Block (int (sector - block * int64 v.PerBlock) * SectorBytes) dst 0 SectorBytes
            true
        else false

// A sector write in two steps: everything that can precede the device write,
// then that write alone. No other device access may come between them.
let private prepareSector (v: Volume) (sector: int64) (src: byte[]) =
    if v.PerBlock = 1 then true
    else
        let block = sector / int64 v.PerBlock
        if accept v (v.Device.Read block v.Block) then
            Array.blit src 0 v.Block (int (sector - block * int64 v.PerBlock) * SectorBytes) SectorBytes
            true
        else false

let private putSector (v: Volume) (sector: int64) (src: byte[]) =
    if v.PerBlock = 1 then accept v (v.Device.Write sector src)
    else accept v (v.Device.Write (sector / int64 v.PerBlock) v.Block)

let private writeSector (v: Volume) (sector: int64) (src: byte[]) =
    prepareSector v sector src && putSector v sector src

let private fence (v: Volume) = accept v (v.Device.Flush ())

let private physical (v: Volume) id = v.Pool + id - 1L
let private valid (v: Volume) id = id > 0L && id < v.Limit

// ---- staged sectors ---------------------------------------------------------

let private reset (v: Volume) =
    if v.Pending > 0L then
        for i = 0 to bucketCount - 1 do v.Buckets.[i] <- None
    clear v.Blank 0 SectorBytes
    v.First <- None
    v.Last <- None
    v.Pending <- 0L
    v.Failure <- if v.Poisoned then Some Uncertain else None

let private bucket (sector: int64) = int (sector &&& 511L)

let private staged (v: Volume) (sector: int64) =
    let mutable p = v.Buckets.[bucket sector]
    while p.IsSome && p.Value.Sector <> sector do p <- p.Value.Chain
    p

let private reserve (v: Volume) (sector: int64) raw : byte[] =
    if healthy v then
        if v.Pending >= v.Capacity then fail v Full
        elif (v.Pending &&& 127L) = 0L && not (v.Room ((v.Pending + 128L) * stagedBytes)) then fail v NoMemory
    if not (healthy v) then v.Blank
    else
        let b = bucket sector
        let p = Some { Sector = sector; Raw = raw; Image = newSector (); Chain = v.Buckets.[b]; Later = None }
        v.Buckets.[b] <- p
        match v.Last with
        | Some last -> last.Later <- p
        | None -> v.First <- p
        v.Last <- p
        v.Pending <- v.Pending + 1L
        p.Value.Image

// The image of a block that will hold file data; the caller overwrites all of it.
// Metadata freed in this transaction may still be staged there. Nothing refers to
// it any more, and a sector may be published only once, so take its image over.
let private rawImage (v: Volume) (sector: int64) : byte[] =
    match staged v sector with
    | Some hit ->
        hit.Raw <- true
        hit.Image
    | None -> reserve v sector true

// The memory form of an index is a 32-way radix page. Its disk form is an
// ordered vector of (logical start, length, physical start) extents and a
// separate CRC array indexed by logical position. Splitting a run on a hole
// punch or merging adjacent writes is local to the dirty leaf at commit.
let private entryAt i = 16 + i * 12
let private extentAt i = 16 + i * 10

let private packIndex (v: Volume) (p: byte[]) =
    let packed = v.Packed
    clear packed 0 SectorBytes
    Array.blit p 0 packed 0 8
    let mutable i = 0
    let mutable runs = 0
    while i < 32 do
        let id = i64 p (entryAt i)
        if id = 0L then i <- i + 1
        else
            let start = i
            while i < 32 && i64 p (entryAt i) = id + int64 (i - start) do
                w32 packed (352 + i * 4) (i32 p (entryAt i + 8))
                i <- i + 1
            let e = extentAt runs
            packed.[e] <- byte start
            packed.[e + 1] <- byte (i - start)
            w64 packed (e + 2) id
            runs <- runs + 1
    w32 packed 8 runs
    Array.blit packed 0 p 0 SectorBytes

let private unpackIndex (v: Volume) (p: byte[]) =
    let packed = v.Packed
    Array.blit p 0 packed 0 SectorBytes
    clear p 8 488
    let runs = i32 packed 8
    if runs < 0 || runs > 32 then fail v Corrupt
    else
        let mutable next = 0
        for i = 0 to runs - 1 do
            let e = extentAt i
            let start = int packed.[e]
            let n = int packed.[e + 1]
            let id = i64 packed (e + 2)
            if start < next || n = 0 || start + n > 32 || not (valid v id && valid v (id + int64 n - 1L)) then
                fail v Corrupt
            else
                for j = start to start + n - 1 do
                    w64 p (entryAt j) (id + int64 (j - start))
                    w32 p (entryAt j + 8) (i32 packed (352 + j * 4))
            next <- start + n

let private load (v: Volume) (sector: int64) line =
    let page = newSector ()
    v.Tags.[line] <- 0L
    if readSector v sector page then
        if not (sealedAt v sector page) then fail v Corrupt
        elif sector >= v.Pool && i32 page 0 = indexMagic then unpackIndex v page
        if healthy v then
            v.Cache.[line] <- page
            v.Tags.[line] <- sector

// A metadata sector as it is on disk, without this transaction's changes.
let private cleanView (v: Volume) (sector: int64) : byte[] =
    let line = int (sector &&& int64 (cacheLines - 1))
    if healthy v && v.Tags.[line] <> sector then load v sector line
    if healthy v then v.Cache.[line] else v.Blank

// A read-only view is a snapshot and stays valid. An edited view is the staged
// image itself, shared by every later view in this operation until reset.
let private view (v: Volume) (sector: int64) edit fresh : byte[] =
    if not (healthy v) then v.Blank
    elif sector < v.MapStart || sector >= v.Total then failView v Corrupt
    else
        match staged v sector with
        | Some hit -> if hit.Raw then failView v Corrupt else hit.Image
        | None ->
            if fresh then reserve v sector false
            else
                let page = cleanView v sector
                if not (healthy v) || not edit then page
                else
                    let dst = reserve v sector false
                    if healthy v then Array.blit page 0 dst 0 SectorBytes
                    dst

// ---- redo log ---------------------------------------------------------------
// Dual-slot A/B redo headers occupy sectors 1 and 2 (`slot = 1 + (gen & 1)`).
// Each write targets the opposite slot with a strictly higher `HeaderGen` and
// sector-bound CRC-32 so a torn header write leaves the previous slot intact.

let private headerSlotForGen (gen: int64) = 1L + (gen &&& 1L)

let private headerImage (v: Volume) (slot: int64) (gen: int64) (count: int64) =
    clear v.Work 0 SectorBytes
    w32 v.Work 0 logMagic
    w64 v.Work 8 v.Sequence
    w64 v.Work 16 count
    w64 v.Work 24 gen
    seal v slot v.Work

let private logHeader (v: Volume) (count: int64) =
    let nextGen = v.HeaderGen + 1L
    let slot = headerSlotForGen nextGen
    headerImage v slot nextGen count
    if writeSector v slot v.Work && fence v then
        v.HeaderGen <- nextGen
        true
    else false

let private tryReadHeaderSlot (v: Volume) (slot: int64) (buf: byte[]) =
    if readSector v slot buf && sealedAt v slot buf && i32 buf 0 = logMagic then
        let seq = i64 buf 8
        let count = i64 buf 16
        let gen = i64 buf 24
        if seq >= 0L && count >= 0L && count <= v.Capacity && gen >= 0L then
            Some (struct (seq, count, gen))
        else None
    else None

// Never trust even the first redo target until the *entire* published
// transaction has passed bounds, uniqueness, serial and CRC checks.
let private replay (v: Volume) =
    let b = v.Work
    let s1 = tryReadHeaderSlot v 1L b
    let s2 = tryReadHeaderSlot v 2L b
    let chosen =
        match s1, s2 with
        | None, None -> None
        | Some a, None -> Some a
        | None, Some c -> Some c
        | Some (struct (seq1, cnt1, gen1)), Some (struct (seq2, cnt2, gen2)) ->
            if gen2 > gen1 || (gen2 = gen1 && seq2 > seq1) then Some (struct (seq2, cnt2, gen2))
            else Some (struct (seq1, cnt1, gen1))
    match chosen with
    | None -> false
    | Some (struct (seq, n, gen)) ->
        v.Sequence <- seq
        v.HeaderGen <- gen
        let mutable i = 0L
        while healthy v && i < n do
            let pos = 3L + 2L * i
            if not (readSector v pos b && sealedAt v pos b) || i32 b 0 <> redoMagic ||
               i64 b 8 <> v.Sequence || i64 b 16 <> i then fail v Journal
            else
                let target = i64 b 24
                if target < v.MapStart || target >= v.Total || (staged v target).IsSome then fail v Journal
                else
                    let p = reserve v target true
                    if not (healthy v && readSector v (pos + 1L) p && checksum v p 0 SectorBytes = i32 b 32) then
                        fail v Journal
            i <- i + 1L
        healthy v

let private checkpoint (v: Volume) =
    // Publish allocation bits last. Until the final barrier the redo
    // header remains authoritative, including if a replay itself crashes.
    for pass = 0 to 1 do
        let mutable p = v.First
        while healthy v && p.IsSome do
            let s = p.Value
            if (s.Sector < v.Pool) = (pass = 1) then
                writeSector v s.Sector s.Image |> ignore
                v.Tags.[int (s.Sector &&& int64 (cacheLines - 1))] <- 0L
            p <- s.Later
    v.Sequence <- v.Sequence + 1L
    healthy v && fence v && logHeader v 0L

// Index images are in disk form afterwards; inode images remain readable.
// `live` is asked once, when only the write that publishes the transaction is
// left. Refusing abandons it with Revoked: nothing changed and the volume stays
// usable. `live` must be pure: neither raise, do I/O nor call the volume.
let private commitWhen (v: Volume) (live: unit -> bool) =
    let mutable p = v.First
    let mutable i = 0L
    while healthy v && p.IsSome do
        let s = p.Value
        if not s.Raw then
            if s.Sector >= v.Pool && i32 s.Image 0 = indexMagic then packIndex v s.Image
            seal v s.Sector s.Image
        let pos = 3L + 2L * i
        let b = v.Work
        clear b 0 SectorBytes
        w32 b 0 redoMagic
        w64 b 8 v.Sequence
        w64 b 16 i
        w64 b 24 s.Sector
        w32 b 32 (checksum v s.Image 0 SectorBytes)
        seal v pos b
        if writeSector v pos b then writeSector v (pos + 1L) s.Image |> ignore
        i <- i + 1L
        p <- s.Later
    if healthy v && v.Pending = 0L then fail v Invalid
    if not (healthy v && fence v) then false
    else
        let nextGen = v.HeaderGen + 1L
        let slot = headerSlotForGen nextGen
        headerImage v slot nextGen v.Pending
        if not (prepareSector v slot v.Work) then false
        elif not (live ()) then
            fail v (Storage BlockClient.Revoked)
            false
        else
            v.Poisoned <- true
            if putSector v slot v.Work && fence v then
                v.HeaderGen <- nextGen
                if checkpoint v then v.Poisoned <- false
                else v.Failure <- Some Uncertain
            else v.Failure <- Some Uncertain
            not v.Poisoned

let private always () = true
let private commit (v: Volume) = commitWhen v always

// ---- watches ----------------------------------------------------------------
//
// Only observed objects have one, kept until the object is removed. Operations
// update them after a commit succeeded, never before, and never for a parent or
// sibling whose links changed.

let private nextSerial (v: Volume) =
    v.Serial <- v.Serial + 1L
    v.Serial

let private findWatch (v: Volume) (id: int64) =
    let mutable p = v.Watches.[bucket id]
    while p.IsSome && p.Value.Object <> id do p <- p.Value.Peer
    p

/// The contents or attributes of `id` changed in the last transaction.
let private touchWatch (v: Volume) (id: int64) =
    match findWatch v id with
    | Some w -> w.Revision <- nextSerial v
    | None -> ()

/// `id` got another parent or name in the last transaction.
let private moveWatch (v: Volume) (id: int64) =
    match findWatch v id with
    | Some w -> w.Location <- nextSerial v
    | None -> ()

/// Detach and forget the watch of `id`, which was removed.
let private dropWatch (v: Volume) (id: int64) =
    let b = bucket id
    let mutable prior : Watch option = None
    let mutable p = v.Watches.[b]
    while p.IsSome && p.Value.Object <> id do
        prior <- p
        p <- p.Value.Peer
    match p with
    | Some w ->
        match prior with
        | Some before -> before.Peer <- w.Peer
        | None -> v.Watches.[b] <- w.Peer
        w.Peer <- None
        w.Attached <- false
    | None -> ()

// ---- allocation -------------------------------------------------------------

let private mapFor (v: Volume) id = v.MapStart + (id - 1L) / int64 mapBits
let private bitFor (id: int64) = int ((id - 1L) % int64 mapBits)
let private occupied (p: byte[]) bit = (int p.[bit >>> 3] &&& (1 <<< (bit &&& 7))) <> 0
let private setBit (p: byte[]) bit on =
    let mask = 1 <<< (bit &&& 7)
    let old = int p.[bit >>> 3]
    p.[bit >>> 3] <- byte (if on then old ||| mask else old &&& (~~~mask))

// Up to `wanted` adjacent free blocks. A block freed by this transaction still
// belongs to the published state, so only logged images may go there. Blocks to
// be written before publication are allocated `privately`: they are free on disk
// as well, and finding none gives id 0 rather than a failure.
let private allocExtent (v: Volume) wanted privately =
    let mutable left = v.Limit - 1L
    let mutable id = 0L
    let mutable run = 0
    while healthy v && left > 0L && id = 0L do
        if v.Hint >= v.Limit then v.Hint <- 1L
        let sector = mapFor v v.Hint
        let p = view v sector false false
        let published = if privately then cleanView v sector else p
        let mutable bit = bitFor v.Hint
        while bit < mapBits && v.Hint < v.Limit && left > 0L && (occupied p bit || occupied published bit) do
            let step =
                if (bit &&& 7) = 0 && left >= 8L && v.Hint + 8L <= v.Limit &&
                   (p.[bit >>> 3] ||| published.[bit >>> 3]) = 255uy then 8 else 1
            v.Hint <- v.Hint + int64 step
            left <- left - int64 step
            bit <- bit + step
        if healthy v && left > 0L && bit < mapBits && v.Hint < v.Limit then
            let bitmap = view v sector true false
            id <- v.Hint
            while healthy v && run < wanted && bit + run < mapBits && v.Hint < v.Limit &&
                  not (occupied bitmap (bit + run) || occupied published (bit + run)) do
                setBit bitmap (bit + run) true
                run <- run + 1
                v.Hint <- v.Hint + 1L
    if id = 0L && not privately then fail v Full
    struct (id, run)

let private alloc v =
    let struct (id, _) = allocExtent v 1 false
    id

let private free (v: Volume) id =
    if not (valid v id) || id = RootId then fail v Corrupt
    else
        let p = view v (mapFor v id) true false
        let bit = bitFor id
        if not (occupied p bit) then fail v Corrupt else setBit p bit false

// ---- inodes and radix trees -------------------------------------------------
//
// Inode: +0 magic, +4 kind, +8 id, +16 size or entry count, +24 parent,
// +32 tree root, +40 tree depth, +44 name length, +48 next sibling, +56 previous
// sibling, +64 next in hash chain, +72 first child, +80 attributes, +96 name.

let private node (v: Volume) id edit : byte[] =
    if not (valid v id) then failView v Corrupt
    else
        let p = view v (physical v id) edit false
        let kind = i32 p 4
        let depth = i32 p 40
        let length = i32 p 44
        if i32 p 0 <> inodeMagic || i64 p 8 <> id || i64 p 16 < 0L || depth < 0 || depth > 11 ||
           length < 0 || length > 255 || (kind <> DirectoryKind && kind <> FileKind) then failView v Corrupt
        else p

let private initNode (p: byte[]) id kind parent =
    clear p 0 SectorBytes
    w32 p 0 inodeMagic
    w32 p 4 kind
    w64 p 8 id
    w64 p 24 parent

let private ofKind (v: Volume) id kind edit : byte[] =
    let p = node v id edit
    if healthy v && i32 p 4 <> kind then failView v Invalid else p
let private directory v id edit = ofKind v id DirectoryKind edit
let private file v id edit = ofKind v id FileKind edit

let private index (v: Volume) id depth edit fresh : byte[] =
    if not (valid v id) then failView v Corrupt
    else
        let p = view v (physical v id) edit fresh
        if fresh then
            clear p 0 SectorBytes
            w32 p 0 indexMagic
            w32 p 4 depth
        elif i32 p 0 <> indexMagic || i32 p 4 <> depth then fail v Corrupt
        p

// Where an object number is stored: a tree entry (with a CRC at +8 in a leaf),
// an inode field or a hash chain link. A missing one is the zeroed blank page.
type private Slot = { Page: byte[]; At: int }
let private slotId (s: Slot) = i64 s.Page s.At

// A sparse radix-32 tree grows upwards as needed. Eleven levels cover
// all non-negative int64 byte offsets. A missing subtree is a hole.
let private slot (v: Volume) (inode: byte[]) (key: int64) edit create : Slot =
    let mutable depth = i32 inode 40
    let mutable root = i64 inode 32
    while create && healthy v && (key >>> (5 * depth)) <> 0L do
        if root <> 0L then
            let id = alloc v
            let p = index v id (depth + 1) true true
            w64 p (entryAt 0) root
            root <- id
            w64 inode 32 root
        depth <- depth + 1
        w32 inode 40 depth
    if create && depth = 0 then
        depth <- 1
        w32 inode 40 depth
    let mutable at = { Page = inode; At = 32 }
    let mutable reached = false
    if (key >>> (5 * depth)) <> 0L then depth <- 0
    while depth > 0 && healthy v do
        let id = slotId at
        if id = 0L && not create then
            depth <- 0
            reached <- false
        else
            let child = if id = 0L then alloc v else id
            if id = 0L then w64 at.Page at.At child
            let p = index v child depth edit (id = 0L)
            depth <- depth - 1
            at <- { Page = p; At = entryAt (int ((key >>> (5 * depth)) &&& 31L)) }
            reached <- true
    if healthy v && reached then at else { Page = v.Blank; At = 0 }

let private hasChildren (p: byte[]) =
    let mutable i = 0
    while i < 32 && i64 p (entryAt i) = 0L do i <- i + 1
    i < 32

let rec private prune (v: Volume) (page: byte[]) at depth (key: int64) =
    let id = i64 page at
    if id <> 0L && depth > 0 && healthy v then
        let p = index v id depth true false
        prune v p (entryAt (int ((key >>> (5 * (depth - 1))) &&& 31L))) (depth - 1) key
        if healthy v && not (hasChildren p) then
            w64 page at 0L
            free v id

// Drop a subtree without pinning it in the transaction. Only allocation
// maps and the partial path at the truncation boundary need redo images.
let rec private dropTree (v: Volume) id depth =
    if healthy v && id <> 0L then
        if depth > 0 then
            let p = index v id depth false false
            for i = 0 to 31 do dropTree v (i64 p (entryAt i)) (depth - 1)
        free v id

// ---- directories ------------------------------------------------------------

// Directory keys are 20 bits of CRC32. Each bucket is an exact-match
// chain; separate sibling links make readdir linear even for sparse keys.
let private keyOf v (b: byte[]) first count = int64 (checksum v b first count &&& 0xFFFFF)

let private find (v: Volume) dir (name: byte[]) =
    let parent = directory v dir false
    let dots = if isNull name then 0 else dotName name
    if dots = 1 then dir
    elif dots = 2 then i64 parent 24
    elif not (validName name) then
        fail v Invalid
        0L
    else
        let mutable left = i64 parent 16
        let mutable id = slotId (slot v parent (keyOf v name 0 name.Length) false false)
        let mutable found = 0L
        while healthy v && id <> 0L && found = 0L do
            let p = node v id false
            if left <= 0L || i64 p 24 <> dir then fail v Corrupt
            elif i32 p 44 = name.Length && same p 96 name 0 name.Length then found <- id
            else id <- i64 p 64
            left <- left - 1L
        found

let private link (v: Volume) dir (child: byte[]) (name: byte[]) =
    let parent = directory v dir true
    let id = i64 child 8
    let head = slot v parent (keyOf v name 0 name.Length) true true
    if healthy v then
        let firstChild = i64 parent 72
        if firstChild <> 0L then w64 (node v firstChild true) 56 id
        w64 child 24 dir
        w32 child 44 name.Length
        w64 child 48 firstChild
        w64 child 56 0L
        w64 child 64 (slotId head)
        clear child 96 256
        Array.blit name 0 child 96 name.Length
        w64 head.Page head.At id
        w64 parent 72 id
        w64 parent 16 (i64 parent 16 + 1L)

let private detach (v: Volume) (child: byte[]) =
    let parent = directory v (i64 child 24) true
    let id = i64 child 8
    let key = keyOf v child 96 (i32 child 44)
    let mutable head = slot v parent key true false
    let mutable left = i64 parent 16
    while healthy v && left > 0L && slotId head <> 0L && slotId head <> id do
        head <- { Page = node v (slotId head) true; At = 64 }
        left <- left - 1L
    if healthy v then
        if id = 0L || slotId head <> id then fail v Corrupt
        else
            w64 head.Page head.At (i64 child 64)
            prune v parent 32 (i32 parent 40) key
            let next = i64 child 48
            let prev = i64 child 56
            if prev = 0L then w64 parent 72 next else w64 (node v prev true) 48 next
            if next <> 0L then w64 (node v next true) 56 prev
            w64 parent 16 (i64 parent 16 - 1L)

// The inode of `name`, created if absent. Only a file may already exist.
let private make (v: Volume) dir (name: byte[]) kind edit : byte[] =
    if not (validName name) || (kind <> FileKind && kind <> DirectoryKind) then failView v Invalid
    else
        let found = find v dir name
        if not (healthy v) then v.Blank
        elif found <> 0L then
            let p = node v found edit
            if kind <> FileKind || i32 p 4 <> kind then failView v Exists else p
        else
            let id = alloc v
            if not (healthy v) then v.Blank
            else
                let p = view v (physical v id) true true
                initNode p id kind dir
                link v dir p name
                p

let private destroy (v: Volume) (child: byte[]) =
    if i32 child 4 = DirectoryKind && i64 child 16 <> 0L then fail v NotEmpty
    else
        detach v child
        dropTree v (i64 child 32) (i32 child 40)
        let attr = i64 child 80
        if attr <> 0L then free v attr
        free v (i64 child 8)
        clear child 0 SectorBytes

// ---- file data --------------------------------------------------------------

let private dataRead (v: Volume) (leaf: byte[]) at (dst: byte[]) =
    let id = i64 leaf at
    if id = 0L then clear dst 0 SectorBytes
    elif not (valid v id) then fail v Corrupt
    elif readSector v (physical v id) dst && checksum v dst 0 SectorBytes <> i32 leaf (at + 8) then fail v Corrupt

let rec private trim (v: Volume) (page: byte[]) at depth (keep: int64) =
    let id = i64 page at
    if healthy v && id <> 0L && keep < (1L <<< (5 * depth)) then
        if keep = 0L then
            dropTree v id depth
            w64 page at 0L
        elif depth > 0 then
            let p = index v id depth true false
            let span = 1L <<< (5 * (depth - 1))
            for i = 0 to 31 do
                let e = entryAt i
                trim v p e (depth - 1) (max 0L (keep - int64 i * span))
                if i64 p e = 0L then w32 p (e + 8) 0
            if healthy v && not (hasChildren p) then
                free v id
                w64 page at 0L

// Whole-file replacement (`fresh`) builds a private tree before retiring the
// old one. Its data need not be logged; the publication barrier orders it.
// Ordinary writes journal data too, so a full disk can still overwrite.
let private writePart (v: Volume) (p: byte[]) (offset: int64) (source: Source) (start: int64) (length: int64) fresh =
    let direct = if fresh then source.Drain else None
    let mutable at = 0L
    while healthy v && at < length do
        let pos = offset + at
        let key = pos >>> 9
        let within = int (pos &&& 511L)
        let leaf = slot v p key true true
        let old = slotId leaf
        // No run is longer than a leaf, so 32 sectors bound this step.
        let rest = int (min (length - at) 16384L)
        let mutable wanted = 1
        if healthy v && old = 0L then
            let stop = min (32 - int (key &&& 31L)) ((rest + within + 511) / SectorBytes)
            while wanted < stop && i64 leaf.Page (leaf.At + wanted * 12) = 0L do wanted <- wanted + 1
        let struct (firstBlock, run) = if old = 0L then allocExtent v wanted false else struct (old, 1)
        let full =
            match direct with
            | Some d when healthy v ->
                let n = min run (rest / SectorBytes)
                for k = 0 to n - 1 do
                    let sector = physical v (firstBlock + int64 k)
                    v.Tags.[int (sector &&& int64 (cacheLines - 1))] <- 0L
                if n > 0 && not (d.Sectors (physical v firstBlock) n (start + at)) then
                    fail v (Storage BlockClient.IoError)
                n
            | _ -> 0
        let mutable j = 0
        while j < run && healthy v do
            let id = firstBlock + int64 j
            let e = leaf.At + j * 12
            let skip = if j = 0 then within else 0
            let n = int (min (int64 (SectorBytes - skip)) (length - at))
            if not (valid v id) then fail v Corrupt
            else
                let sum =
                    match direct with
                    | Some d when j < full -> d.Checksum (start + at)
                    | _ ->
                        let sector = physical v id
                        let dst = if fresh then v.Data else reserve v sector true
                        if healthy v && n < SectorBytes then dataRead v leaf.Page e dst
                        if healthy v && not (source.Get (start + at) dst skip n) then fail v Transfer
                        if fresh && healthy v then
                            // Invalidate any stale cached metadata tag on this reallocated data sector.
                            v.Tags.[int (sector &&& int64 (cacheLines - 1))] <- 0L
                            writeSector v sector dst |> ignore
                        checksum v dst 0 SectorBytes
                w64 leaf.Page e id
                w32 leaf.Page (e + 8) sum
            at <- at + int64 n
            j <- j + 1
    if length > 0L then w64 p 16 (max (i64 p 16) (offset + length))

let private readPart (v: Volume) (p: byte[]) (offset: int64) (count: int64) (sink: Sink) =
    let mutable at = 0L
    while at < count && healthy v do
        let pos = offset + at
        let within = int (pos &&& 511L)
        let key = pos >>> 9
        let leaf = slot v p key false false
        let b = slotId leaf
        let mutable length = int (min (int64 (SectorBytes - within)) (count - at))
        match sink.Fill with
        | Some d when healthy v && length = SectorBytes && b <> 0L && (at &&& 511L) = 0L ->
            // Coalesce within one leaf, whose CRC slots cover the whole run.
            let maxRun = int (min (int64 (32 - int (key &&& 31L))) ((count - at) / 512L))
            let mutable run = 1
            while run < maxRun && i64 leaf.Page (leaf.At + run * 12) = b + int64 run do run <- run + 1
            length <- run * SectorBytes
            if not (valid v b && valid v (b + int64 run - 1L)) then fail v Corrupt
            elif not (d.Sectors (physical v b) run at) then fail v (Storage BlockClient.IoError)
            else
                for j = 0 to run - 1 do
                    if d.Checksum (at + int64 j * 512L) <> i32 leaf.Page (leaf.At + j * 12 + 8) then fail v Corrupt
        | _ ->
            if healthy v then dataRead v leaf.Page leaf.At v.Data
            if healthy v && not (sink.Put at v.Data within length) then fail v Transfer
        at <- at + int64 length

// Patches of at most this many sectors log their changes to existing sectors.
let private rawPatchSectors = 16L

// Stage a whole patch on the inode image `p`: keep a prefix of the old contents,
// leave a hole up to the final length and overlay the sorted, disjoint ranges.
// Only the sectors of ranges and of a cut tail are visited. New sectors, and all
// of a large patch, go to private blocks that nothing published refers to. A few
// existing sectors, or any once private blocks run out, go through the redo log.
let private validDraftPatch (patch: VfsScope.DraftPatch) (size: int64) : bool =
    if isNull patch.Ranges || patch.BaseLength < 0L || patch.FinalLength < 0L || patch.BaseLength > size then false
    else
        let ranges = patch.Ranges
        let mutable ok = true
        let mutable prevEnd = 0L
        let mutable i = 0
        while ok && i < ranges.Length do
            let rng = ranges.[i]
            if isNull rng.Bytes || rng.Bytes.Length <= 0 || rng.Offset < 0L ||
               rng.Offset > patch.FinalLength - int64 rng.Bytes.Length ||
               (i > 0 && rng.Offset < prevEnd) then
                ok <- false
            else
                prevEnd <- rng.Offset + int64 rng.Bytes.Length
            i <- i + 1
        ok

let private stagePatch (v: Volume) (p: byte[]) (patch: VfsScope.DraftPatch) =
    let size = i64 p 16
    if not (validDraftPatch patch size) then
        fail v Invalid
    else
    let ranges = patch.Ranges
    let keep = min patch.BaseLength (min size patch.FinalLength)
    let tail = int (keep &&& 511L)
    let tailKey = keep >>> 9
    // The cut sector, until it is done: its old bytes past `keep` must not
    // reappear, even if no range touches it. Bytes past an uncut end are zero.
    let mutable cut = -1L
    if healthy v && keep < size then
        trim v p 32 (i32 p 40) (tailKey + (if tail = 0 then 0L else 1L))
        if tail > 0 && slotId (slot v p tailKey false false) <> 0L then cut <- tailKey
    let mutable dirty = 0L
    for r = 0 to ranges.Length - 1 do
        let first = ranges.[r].Offset
        dirty <- dirty + ((first + int64 ranges.[r].Bytes.Length - 1L) >>> 9) - (first >>> 9) + 1L
    let mutable spare = true        // private blocks may be left
    let mutable r = 0
    let mutable at = 0              // within range r
    while healthy v && (cut >= 0L || r < ranges.Length) do
        let next = if r < ranges.Length then (ranges.[r].Offset + int64 at) >>> 9 else maxInt64
        let key = if cut >= 0L then min cut next else next
        if key = cut then cut <- -1L
        let leaf = slot v p key true true
        let old = slotId leaf
        let whole =
            key = next && ((ranges.[r].Offset + int64 at) &&& 511L) = 0L &&
            ranges.[r].Bytes.Length - at >= SectorBytes
        if healthy v && not whole then dataRead v leaf.Page leaf.At v.Data
        if tail > 0 && key = tailKey then clear v.Data tail (SectorBytes - tail)
        let mutable more = (key = next)
        while more do
            let bytes = ranges.[r].Bytes
            let within = int ((ranges.[r].Offset + int64 at) &&& 511L)
            let n = min (SectorBytes - within) (bytes.Length - at)
            Array.blit bytes at v.Data within n
            at <- at + n
            if at = bytes.Length then
                r <- r + 1
                at <- 0
            more <- r < ranges.Length && ((ranges.[r].Offset + int64 at) >>> 9) = key
        let mutable block = 0L
        if healthy v && spare && (old = 0L || dirty > rawPatchSectors) then
            let struct (id, _) = allocExtent v 1 true
            block <- id
            spare <- id <> 0L
        if healthy v then
            if block <> 0L then
                // The block may have been metadata once and still be cached as such.
                let sector = physical v block
                v.Tags.[int (sector &&& int64 (cacheLines - 1))] <- 0L
                if writeSector v sector v.Data && old <> 0L then free v old
            else
                block <- if old <> 0L then old else alloc v
                if healthy v then
                    let image = rawImage v (physical v block)
                    if healthy v then Array.blit v.Data 0 image 0 SectorBytes
        if healthy v then
            w64 leaf.Page leaf.At block
            w32 leaf.Page (leaf.At + 8) (checksum v v.Data 0 SectorBytes)
    if healthy v then w64 p 16 patch.FinalLength

// ---- attributes -------------------------------------------------------------
//
// One sector: +0 magic, +4 count, +8 records as in `Attributes`, up to +496.

let private attributePage (v: Volume) (inode: byte[]) : byte[] =
    let id = i64 inode 80
    if id = 0L then
        let b = newSector ()
        w32 b 0 attrMagic
        b
    elif not (valid v id) then failView v Corrupt
    else view v (physical v id) false false

/// The end of the last record, or 8 after a failure.
let private attributeEnd (v: Volume) (page: byte[]) =
    let count = i32 page 4
    let mutable finish = 8
    let mutable i = 0
    while i < count && finish <= 494 do
        finish <- finish + 2 + int page.[finish] + int page.[finish + 1]
        i <- i + 1
    if i32 page 0 <> attrMagic || i <> count || finish > mapBytes then fail v Corrupt
    if healthy v then finish else 8

let private validKey (key: byte[]) = not (isNull key) && key.Length >= 1 && key.Length <= 255

// Replace (Some) or remove (None) one key; removing an absent key succeeds.
let private changeAttribute (v: Volume) id (key: byte[]) (value: byte[] option) =
    let p = node v id true
    let page = attributePage v p
    let finish = attributeEnd v page
    let next = newSector ()
    let mutable pos = 8
    let mutable dst = 8
    let mutable kept = 0
    while pos < finish && healthy v do
        let keyLength = int page.[pos]
        let size = 2 + keyLength + int page.[pos + 1]
        if keyLength <> key.Length || not (same page (pos + 2) key 0 keyLength) then
            Array.blit page pos next dst size
            kept <- kept + 1
            dst <- dst + size
        pos <- pos + size
    let changed = value.IsSome || kept <> i32 page 4
    match value with
    | Some bytes ->
        if dst + 2 + key.Length + bytes.Length > mapBytes then fail v Full
        else
            next.[dst] <- byte key.Length
            next.[dst + 1] <- byte bytes.Length
            Array.blit key 0 next (dst + 2) key.Length
            Array.blit bytes 0 next (dst + 2 + key.Length) bytes.Length
            kept <- kept + 1
    | None -> ()
    if healthy v then
        let old = i64 p 80
        if kept = 0 then
            if old <> 0L then free v old
            w64 p 80 0L
        else
            let block = if old = 0L then alloc v else old
            w64 p 80 block
            w32 next 0 attrMagic
            w32 next 4 kept
            if healthy v then
                let image = view v (physical v block) true true
                Array.blit next 0 image 0 SectorBytes
    if commit v && changed then touchWatch v id

// ---- ownership audit --------------------------------------------------------

// Ownership is collected sparsely: an empty multi-terabyte volume must not
// need a bitmap in memory proportional to its capacity.
type private Owned = { Group: int64; Bits: byte[]; Following: Owned option }
// Remaining siblings of each open directory; an arbitrarily deep directory
// never recurses.
type private Frame = { Remaining: int64; Above: Frame option }
type private Audit = { Seen: Owned option[]; mutable Held: int64 }

let private ownedBits = 31744L      // eight allocation maps
let private frameBytes = 64L

let private hold (v: Volume) (audit: Audit) bytes =
    audit.Held <- audit.Held + bytes
    if not (v.Room audit.Held) then fail v NoMemory

let private owned (audit: Audit) (group: int64) =
    let mutable p = audit.Seen.[bucket group]
    while p.IsSome && p.Value.Group <> group do p <- p.Value.Following
    p

let private mark (v: Volume) (audit: Audit) id =
    if not (valid v id) then fail v Corrupt
    elif healthy v then
        let group = (id - 1L) / ownedBits
        let bit = int (id - 1L - group * ownedBits)
        if (owned audit group).IsNone then
            hold v audit 4096L
            if healthy v then
                let b = bucket group
                audit.Seen.[b] <-
                    Some { Group = group; Bits = Array.zeroCreate<byte> (8 * mapBytes); Following = audit.Seen.[b] }
        match owned audit group with
        | Some chunk -> if occupied chunk.Bits bit then fail v Corrupt else setBit chunk.Bits bit true
        | None -> ()

// The leaves of a directory are inodes, which the sibling walk marks.
let rec private markTree (v: Volume) (audit: Audit) isDir id depth =
    if healthy v && id <> 0L then
        if depth > 0 then
            mark v audit id
            let p = index v id depth false false
            for i = 0 to 31 do markTree v audit isDir (i64 p (entryAt i)) (depth - 1)
        elif not isDir then mark v audit id

// `allowed` decides, by name, which directories may sit directly under the root.
// Anything below an allowed one is reached only through it, so needs no check of
// its own; every structural check applies throughout.
let private auditAll (v: Volume) (allowed: byte[] -> bool) =
    let audit = { Seen = Array.create bucketCount None; Held = 0L }
    let mutable frames : Frame option = None
    let mutable id = RootId
    let mutable parent = RootId
    let mutable prev = 0L
    let mutable left = 1L
    while id <> 0L && healthy v do
        mark v audit id
        let p = node v id false
        let isDir = i32 p 4 = DirectoryKind
        if healthy v then
            let linked = left > 0L && i64 p 56 = prev && i64 p 24 = parent
            if not linked then fail v Corrupt
            elif id <> RootId then
                let name = Array.sub p 96 (i32 p 44)
                if not (validName name) || (isDir && parent = RootId && not (allowed name)) ||
                   find v parent name <> id then fail v Corrupt
        let attr = i64 p 80
        if attr <> 0L then
            mark v audit attr
            attributeEnd v (attributePage v p) |> ignore
        markTree v audit isDir (i64 p 32) (i32 p 40)
        let firstChild = i64 p 72
        if isDir && firstChild <> 0L then
            hold v audit frameBytes
            frames <- Some { Remaining = left - 1L; Above = frames }
            parent <- id
            id <- firstChild
            prev <- 0L
            left <- i64 p 16
        else
            if isDir && i64 p 16 <> 0L then fail v Corrupt
            left <- left - 1L
            prev <- id
            id <- i64 p 48
            while id = 0L && healthy v && frames.IsSome do
                if left <> 0L then fail v Corrupt
                let frame = frames.Value
                left <- frame.Remaining
                frames <- frame.Above
                audit.Held <- audit.Held - frameBytes
                let dir = directory v parent false
                prev <- parent
                parent <- i64 dir 24
                id <- i64 dir 48
    if healthy v && left <> 0L then fail v Corrupt
    let none = newSector ()
    let mutable i = 0L
    while healthy v && i < v.Maps do
        let map = view v (v.MapStart + i) false false
        let matches =
            match owned audit (i / 8L) with
            | Some chunk -> same map 0 chunk.Bits (int (i &&& 7L) * mapBytes) mapBytes
            | None -> same map 0 none 0 mapBytes
        if not matches then fail v Corrupt
        i <- i + 1L

// ---- volume lifetime --------------------------------------------------------

let private newCrcTable () =
    Array.init 256 (fun i ->
        let mutable c = uint32 i
        for _ = 1 to 8 do
            c <- (c >>> 1) ^^^ (if (c &&& 1u) = 0u then 0u else 0xedb88320u)
        c)

let private describe (device: BlockClient.Device) (room: int64 -> bool) : Result<Volume, ErrorCode> =
    if not (device.IsLive ()) then Error (Storage BlockClient.Revoked)
    elif device.BlockSize < SectorBytes || device.BlockSize % SectorBytes <> 0 then Error Invalid
    elif not device.Writable then Error ReadOnly
    else
        let perBlock = device.BlockSize / SectorBytes
        if device.Capacity <= 0L || device.Capacity > maxInt64 / int64 perBlock then Error Invalid
        else
            let total = device.Capacity * int64 perBlock
            // Each redo entry is a descriptor/image pair. Reserve enough entries
            // for every allocation map plus even a whole-volume file's radix tree.
            let maps = total / int64 mapBits + 1L
            let capacity = max 96L (total / 24L + maps)
            let mapStart = 3L + capacity * 2L
            let pool = mapStart + maps
            let limit = total - pool + 1L
            if limit <= 1L then Error Invalid
            else
                Ok { Device = device
                     PerBlock = perBlock
                     Block = Array.zeroCreate<byte> (if perBlock = 1 then 0 else device.BlockSize)
                     Room = room
                     Crc = newCrcTable ()
                     Total = total
                     Maps = maps
                     Capacity = capacity
                     MapStart = mapStart
                     Pool = pool
                     Limit = limit
                     Cache = Array.create cacheLines (newSector ())
                     Tags = Array.create cacheLines 0L
                     Buckets = Array.create bucketCount None
                     Watches = Array.create bucketCount None
                     Blank = newSector ()
                     Work = newSector ()
                     Packed = newSector ()
                     Data = newSector ()
                     Opened = true
                     Ready = false
                     Running = false
                     Poisoned = false
                     Failure = None
                     Sequence = 0L
                     HeaderGen = 0L
                     Serial = 0L
                     Hint = 1L
                     First = None
                     Last = None
                     Pending = 0L }

let private isSuper (v: Volume) (b: byte[]) =
    sealedAt v 0L b && i32 b 0 = superMagic && i32 b 4 = 2 && i64 b 8 = v.Total &&
    i64 b 16 = v.Capacity && i64 b 24 = v.MapStart && i64 b 32 = v.Pool

/// Write an empty volume. Refuses, with Exists, a device whose first sector is
/// not all zero. The superblock is written last: an interrupted format leaves
/// that sector blank.
let format (device: BlockClient.Device) : Result<unit, ErrorCode> =
    match describe device anyRoom with
    | Error e -> Error e
    | Ok v ->
        let b = v.Work
        if not (readSector v 0L b) then Error (reason v)
        elif not (allZero b) then Error Exists
        else
            headerImage v 1L 0L 0L
            let mutable ok = writeSector v 1L v.Work && fence v && logHeader v 0L
            let mutable i = 0L
            while ok && i < v.Maps do
                clear b 0 SectorBytes
                if i = 0L then b.[0] <- 1uy
                seal v (v.MapStart + i) b
                ok <- writeSector v (v.MapStart + i) b
                i <- i + 1L
            if ok then
                initNode b RootId DirectoryKind RootId
                seal v v.Pool b
                ok <- writeSector v v.Pool b && fence v
            if ok then
                clear b 0 SectorBytes
                w32 b 0 superMagic
                w32 b 4 2
                w64 b 8 v.Total
                w64 b 16 v.Capacity
                w64 b 24 v.MapStart
                w64 b 32 v.Pool
                seal v 0L b
                ok <- writeSector v 0L b && fence v
            if ok then Ok () else Error (reason v)

/// Check the geometry and replay a published transaction. None means that the
/// first sector is blank, so the device may be formatted. A recovered volume
/// accepts only `audit`, `auditRoot`, `rootMarker`, `activate` and `close`.
///
/// `room` is the owner's memory policy: may one operation retain this many
/// bytes in total? A refusal fails the operation with NoMemory (or Journal
/// during recovery). An audit needs about 1/4000 of the space in use. A change
/// needs 640 bytes per metadata sector it touches: about 1/3000 of the space
/// freed, or 1/25 of the length given to `replace`. `read` needs nothing, and
/// `write` no more than its fixed step.
let recover (device: BlockClient.Device) (room: int64 -> bool) : Result<Volume option, ErrorCode> =
    match describe device room with
    | Error e -> Error e
    | Ok v ->
        if not (readSector v 0L v.Work) then Error (reason v)
        elif allZero v.Work then Ok None
        elif not (isSuper v v.Work) then Error Corrupt
        elif not (replay v) || (v.Pending > 0L && not (checkpoint v)) then Error Journal
        else
            reset v
            Ok (Some v)

// Every public operation runs here: it starts and ends with nothing staged.
let private run (v: Volume) ready (action: unit -> 'T) : Result<'T, ErrorCode> =
    if v.Running then Error Busy
    elif not v.Opened || v.Ready <> ready then Error Closed
    elif v.Poisoned then Error Uncertain
    elif not (v.Device.IsLive ()) then Error (Storage BlockClient.Revoked)
    else
        v.Running <- true
        reset v
        let value = action ()
        let result =
            match v.Failure with
            | Some e -> Error e
            | None -> Ok value
        reset v
        v.Running <- false
        result

/// Prove that no reachable object aliases free space or a second owner, and that
/// every allocated object is reachable. File data is not read: its CRCs are
/// always checked on access. Without `directories` only the root may be one.
let audit (v: Volume) (directories: bool) : Result<unit, ErrorCode> =
    run v false (fun () -> auditAll v (fun _ -> directories))

/// The same proof as `audit`, but a directory directly under the root must have a
/// name that `allowed` accepts; its whole subtree is then permitted. Any other
/// top-level directory gives Corrupt. Regular files in the root are always
/// permitted. `allowed` must neither raise nor call the volume.
let auditRoot (v: Volume) (allowed: byte[] -> bool) : Result<unit, ErrorCode> =
    run v false (fun () -> auditAll v allowed)

/// Before activation: is the root entry `name` a regular file holding exactly
/// `expected`? A missing entry, another kind, length or content is Ok false. A bad
/// name is Invalid; storage and corruption errors propagate. Nothing is read
/// unless the length matches, and then one sector at a time, always to the end:
/// a mismatch never hides a damaged sector.
let rootMarker (v: Volume) (name: byte[]) (expected: byte[]) : Result<bool, ErrorCode> =
    // `find` would resolve "." and "..", so they are refused here.
    if not (validName name) || isNull expected then Error Invalid
    else
        run v false (fun () ->
            let id = find v RootId name
            if id = 0L then false
            else
                let p = node v id false
                if not (healthy v) || i32 p 4 <> FileKind || i64 p 16 <> int64 expected.Length then false
                else
                    let equal : bool ref = ref true
                    let compare : Sink =
                        { Put = fun at src offset count ->
                            if not (withinArray expected at count && same src offset expected (int at) count) then
                                equal.Value <- false
                            true
                          Fill = None }
                    readPart v p 0L (int64 expected.Length) compare
                    equal.Value)

/// Check the root, count the mount and accept file operations.
let activate (v: Volume) : Result<unit, ErrorCode> =
    let result =
        run v false (fun () ->
            let root = directory v RootId false
            let map = view v v.MapStart false false
            if healthy v && (i64 root 24 <> RootId || not (occupied map 0)) then fail v Corrupt
            let b = v.Work
            if healthy v && readSector v 0L b then
                if not (isSuper v b) then fail v Corrupt
                else
                    w64 b 40 (i64 b 40 + 1L)
                    seal v 0L b
                    if writeSector v 0L b then fence v |> ignore)
    match result with
    | Ok () ->
        v.Ready <- true
        Ok ()
    | Error e -> Error e

/// Stop using the volume. Nothing is pending between operations, so this does
/// no I/O. The device stays open. Idempotent.
let close (v: Volume) : unit =
    v.Ready <- false
    v.Opened <- false

/// Recover and activate an existing volume, checking metadata on access.
let openVolume (device: BlockClient.Device) (room: int64 -> bool) : Result<Volume, ErrorCode> =
    match recover device room with
    | Error e -> Error e
    | Ok None -> Error NotFound
    | Ok (Some v) ->
        match activate v with
        | Ok () -> Ok v
        | Error e ->
            close v
            Error e

/// Open a volume for the duration of `action` only.
let withVolume (device: BlockClient.Device) (room: int64 -> bool) (action: Volume -> Result<'T, ErrorCode>) : Result<'T, ErrorCode> =
    match openVolume device room with
    | Error e -> Error e
    | Ok v ->
        try action v
        finally close v

// ---- file operations --------------------------------------------------------
//
// Ids are stable until their object is removed, and may then be reused.

/// Order and complete all earlier writes to the device.
let sync (v: Volume) : Result<unit, ErrorCode> =
    run v true (fun () -> fence v |> ignore)

/// Resolve one name, including "." and "..".
let lookup (v: Volume) (dir: int64) (name: byte[]) : Result<int64, ErrorCode> =
    run v true (fun () ->
        let id = find v dir name
        if id = 0L then fail v NotFound
        id)

let private statOf (p: byte[]) : Stat = { Kind = i32 p 4; Size = i64 p 16; Parent = i64 p 24 }

let stat (v: Volume) (id: int64) : Result<Stat, ErrorCode> =
    run v true (fun () -> statOf (node v id false))

/// Up to `limit` entries, newest first, from the start (cookie 0) or from an
/// earlier `Next`. Removing the entry a cookie names invalidates the cookie.
let list (v: Volume) (dir: int64) (cookie: int64) (limit: int) : Result<Listing, ErrorCode> =
    if cookie < 0L || limit <= 0 then Error Invalid
    else
        run v true (fun () ->
            let p = directory v dir false
            let entries = ResizeArray<Entry>()
            let mutable child = if cookie = 0L then i64 p 72 else cookie
            while healthy v && child <> 0L && entries.Count < limit do
                let q = node v child false
                if i64 q 24 <> dir || child = dir then fail v Corrupt
                else
                    entries.Add { Id = child; Info = statOf q; Name = Array.sub q 96 (i32 q 44) }
                    child <- i64 q 48
            let listing : Listing = { Parent = i64 p 24; Entries = entries; Next = child }
            listing)

/// Create an empty file or directory. An existing file is left as it is and its
/// id returned; an existing directory, or another kind, gives Exists.
let create (v: Volume) (dir: int64) (name: byte[]) (kind: int) : Result<int64, ErrorCode> =
    run v true (fun () ->
        let p = make v dir name kind false
        if healthy v && v.Pending > 0L then commit v |> ignore
        i64 p 8)

/// Create or atomically replace a whole file, returning its id.
let replace (v: Volume) (dir: int64) (name: byte[]) (length: int64) (source: Source) : Result<int64, ErrorCode> =
    if length < 0L then Error Invalid
    else
        run v true (fun () ->
            let p = make v dir name FileKind true
            if healthy v then
                let id = i64 p 8
                let prior = i64 p 32
                let depth = i32 p 40
                w64 p 32 0L
                w32 p 40 0
                w64 p 16 0L
                writePart v p 0L source 0L length true
                dropTree v prior depth
                if commit v then touchWatch v id
                id
            else 0L)

/// Copy up to `count` bytes at `offset` to the sink, returning how many: fewer
/// only at the end of the file. After an error the sink's content is undefined.
let read (v: Volume) (id: int64) (offset: int64) (count: int64) (sink: Sink) : Result<int64, ErrorCode> =
    if offset < 0L || count < 0L then Error Invalid
    else
        run v true (fun () ->
            let p = file v id false
            let size = i64 p 16
            let n = if offset >= size then 0L else min count (size - offset)
            if healthy v then readPart v p offset n sink
            n)

// Bytes journaled per transaction by `write`.
let private writeStep = 32768L

/// Write `count` bytes at `offset`, extending the file as needed; a gap reads as
/// zero. Commits in parts. The result is the length of the durable prefix, which
/// is short if a later part failed; it is an error only if nothing was written.
let write (v: Volume) (id: int64) (offset: int64) (count: int64) (source: Source) : Result<int64, ErrorCode> =
    if offset < 0L || count < 0L || offset > maxInt64 - count then Error Invalid
    else
        run v true (fun () ->
            let mutable at = 0L
            if count = 0L then file v id false |> ignore
            while healthy v && at < count do
                let n = min writeStep (count - at)
                let p = file v id true
                if healthy v then writePart v p (offset + at) source at n false
                if healthy v && commit v then
                    touchWatch v id
                    at <- at + n
                    if at < count then reset v
            // The next operation still reports Uncertain if publication did.
            if at > 0L then v.Failure <- None
            at)

/// Set a file's length. Growing leaves a hole; shrinking frees the tail.
let truncate (v: Volume) (id: int64) (length: int64) : Result<unit, ErrorCode> =
    if length < 0L then Error Invalid
    else
        run v true (fun () ->
            let p = file v id true
            if healthy v && length < i64 p 16 then
                let tail = int (length &&& 511L)
                if tail > 0 then
                    let e = slot v p (length >>> 9) true false
                    let b = slotId e
                    if healthy v && b <> 0L then
                        let data = reserve v (physical v b) true
                        if healthy v then
                            dataRead v e.Page e.At data
                            clear data tail (SectorBytes - tail)
                            w32 e.Page (e.At + 8) (checksum v data 0 SectorBytes)
                trim v p 32 (i32 p 40) ((length >>> 9) + (if tail = 0 then 0L else 1L))
            if healthy v then
                w64 p 16 length
                if commit v then touchWatch v id)

/// Remove an entry of the given kind. A directory must be empty.
let remove (v: Volume) (dir: int64) (name: byte[]) (kind: int) : Result<unit, ErrorCode> =
    if not (validName name) then Error Invalid
    else
        run v true (fun () ->
            let id = find v dir name
            if id = 0L then fail v NotFound
            elif id = RootId then fail v Invalid
            let p = if healthy v then node v id true else v.Blank
            if healthy v && i32 p 4 <> kind then fail v Invalid
            if healthy v then destroy v p
            if healthy v && commit v then dropWatch v id)

/// Move an entry atomically. With `replacing`, an existing target of the same
/// kind (and empty, if a directory) is removed in the same transaction.
let rename (v: Volume) (src: int64) (dst: int64) (oldName: byte[]) (newName: byte[]) (replacing: bool) : Result<unit, ErrorCode> =
    if not (validName oldName && validName newName) then Error Invalid
    else
        run v true (fun () ->
            let id = find v src oldName
            let existing = find v dst newName
            if id = 0L then fail v NotFound
            elif id = RootId then fail v Corrupt
            elif existing <> 0L && existing <> id && not replacing then fail v Exists
            if healthy v && existing <> id then
                let child = node v id true
                if i32 child 4 = DirectoryKind then
                    // A directory must not move below itself.
                    let mutable ancestor = dst
                    let mutable left = v.Limit
                    while healthy v && ancestor <> RootId do
                        if ancestor = id then fail v Invalid
                        elif left <= 0L then fail v Corrupt
                        else ancestor <- i64 (directory v ancestor false) 24
                        left <- left - 1L
                if healthy v && existing <> 0L then
                    let victim = node v existing true
                    if i32 victim 4 <> i32 child 4 then fail v Exists else destroy v victim
                if healthy v then detach v child
                if healthy v then link v dst child newName
                if healthy v && commit v then
                    if existing <> 0L then dropWatch v existing
                    moveWatch v id)

/// All attributes of a file or directory.
let attributes (v: Volume) (id: int64) : Result<Attributes, ErrorCode> =
    run v true (fun () ->
        let page = attributePage v (node v id false)
        let finish = attributeEnd v page
        let all : Attributes = { Count = i32 page 4; Packed = Array.sub page 8 (finish - 8) }
        all)

let getAttribute (v: Volume) (id: int64) (key: byte[]) : Result<byte[], ErrorCode> =
    if not (validKey key) then Error Invalid
    else
        run v true (fun () ->
            let page = attributePage v (node v id false)
            let finish = attributeEnd v page
            let mutable pos = 8
            let mutable found = 0
            while pos < finish && found = 0 && healthy v do
                let keyLength = int page.[pos]
                if keyLength = key.Length && same page (pos + 2) key 0 keyLength then found <- pos
                pos <- pos + 2 + keyLength + int page.[pos + 1]
            if found = 0 then
                fail v NotFound
                Array.zeroCreate<byte> 0
            else Array.sub page (found + 2 + key.Length) (int page.[found + 1]))

/// Keys are 1 to 255 bytes and values up to 255. All attributes of one object
/// share 488 bytes, two of them overhead per attribute; beyond that it is Full.
let setAttribute (v: Volume) (id: int64) (key: byte[]) (value: byte[]) : Result<unit, ErrorCode> =
    if not (validKey key) || isNull value || value.Length > 255 then Error Invalid
    else run v true (fun () -> changeAttribute v id key (Some value))

/// Removing an absent key succeeds.
let removeAttribute (v: Volume) (id: int64) (key: byte[]) : Result<unit, ErrorCode> =
    if not (validKey key) then Error Invalid
    else run v true (fun () -> changeAttribute v id key None)

// ---- observing objects ------------------------------------------------------
//
// For bindings that outlive one call. These helpers belong inside `run`, where a
// callback of the owner cannot change the volume, only close it.

// Heap cost of one watch, rounded up.
let private watchBytes = 128L

let private chargeWatch (v: Volume) =
    if healthy v && not (v.Room watchBytes) then fail v NoMemory

/// Start watching an object that has no watch. Cannot fail.
let private addWatch (v: Volume) (id: int64) : Watch =
    let b = bucket id
    let serial = nextSerial v
    let w : Watch =
        { Object = id; Revision = serial; Location = serial; Attached = true; Peer = v.Watches.[b] }
    v.Watches.[b] <- Some w
    w

/// The shared watch of an existing object; None only after a failure.
let private observe (v: Volume) (id: int64) : Watch option =
    match findWatch v id with
    | Some w -> Some w
    | None ->
        chargeWatch v
        if healthy v then Some (addWatch v id) else None

// Pure, so usable in the predicate of `commitWhen`.
let private volumeLive (v: Volume) =
    v.Opened && v.Ready && not v.Poisoned && v.Device.IsLive ()

// ---- scoped provider --------------------------------------------------------
//
// VfsScope speaks paths of printable ASCII components; the volume itself allows
// other bytes in names. Such a name cannot be opened through a grant, and makes
// listing its directory fail: hiding the entry would falsify quota accounting.

let private scopeListPage = 64
// Largest byte[] the .NET host can allocate.
let private scopeMaxArray = 0x7FFFFFC7L

// Names are checked before use, so Invalid can only mean the wrong kind of object.
let private scopeError (e: ErrorCode) : VfsScope.ScopeError =
    match e with
    | Storage BlockClient.Revoked | Closed -> VfsScope.Revoked
    | Storage BlockClient.Denied | ReadOnly -> VfsScope.Denied
    | Invalid -> VfsScope.NotDirectory
    | NotFound -> VfsScope.NotFound
    | Exists -> VfsScope.AlreadyExists
    | NotEmpty -> VfsScope.NotEmpty
    | Full -> VfsScope.QuotaExceeded
    | Uncertain -> VfsScope.Uncertain
    | _ -> VfsScope.BackendError

let private scopeDone (r: Result<unit, ErrorCode>) : VfsScope.ScopeResult<unit> =
    match r with
    | Ok () -> VfsScope.Ok ()
    | Error e -> VfsScope.Err (scopeError e)

// Printable ASCII except both slashes.
let private scopeChar c = c >= 32 && c < 127 && c <> 47 && c <> 92

let private scopeNameOk (name: string) =
    if name.Length = 0 || name.Length > VfsScope.maxSegmentLen || name = "." || name = ".." then false
    else
        let mutable i = 0
        while i < name.Length && scopeChar (int name.[i]) do i <- i + 1
        i = name.Length

let private scopeEncode (name: string) : byte[] =
    Array.init name.Length (fun i -> byte (int name.[i]))

// Check the stored bytes before building a string.
let private scopeDecode (name: byte[]) : string option =
    let mutable i = 0
    while i < name.Length && scopeChar (int name.[i]) do i <- i + 1
    if i <> name.Length || not (validName name) then None
    else Some (System.String(Array.init name.Length (fun j -> char (int name.[j]))))

// Resolve the first `count` components, after checking all of them.
let private scopeWalk (v: Volume) (path: string[]) count : Result<int64, VfsScope.ScopeError> =
    let mutable id = RootId
    let mutable problem : VfsScope.ScopeError option = None
    for i = 0 to path.Length - 1 do
        if not (scopeNameOk path.[i]) then problem <- Some VfsScope.InvalidPath
    let mutable at = 0
    while at < count && problem.IsNone do
        match lookup v id (scopeEncode path.[at]) with
        | Ok next -> id <- next
        | Error e -> problem <- Some (scopeError e)
        at <- at + 1
    match problem with
    | Some e -> Error e
    | None -> Ok id

let private scopeParent (v: Volume) (path: string[]) (rootError: VfsScope.ScopeError) : Result<int64, VfsScope.ScopeError> =
    if path.Length = 0 then Error rootError else scopeWalk v path (path.Length - 1)

let private scopeLeaf (path: string[]) : byte[] = scopeEncode path.[path.Length - 1]

let private scopeInfo (v: Volume) (path: string[]) : Result<struct (int64 * Stat), VfsScope.ScopeError> =
    match scopeWalk v path path.Length with
    | Error e -> Error e
    | Ok id ->
        match stat v id with
        | Error e -> Error (scopeError e)
        | Ok info -> Ok (struct (id, info))

// A file's id and length.
let private scopeFile (v: Volume) (path: string[]) : Result<struct (int64 * int64), VfsScope.ScopeError> =
    match scopeInfo v path with
    | Error e -> Error e
    | Ok (struct (id, info)) ->
        if info.Kind = FileKind then Ok (struct (id, info.Size)) else Error VfsScope.IsDirectory

// A directory's volume size counts entries, not bytes, so report it as 0.
let private scopeStat (v: Volume) (path: string[]) : VfsScope.ScopeResult<VfsScope.Stat> =
    match scopeInfo v path with
    | Error e -> VfsScope.Err e
    | Ok (struct (_, info)) ->
        let result : VfsScope.Stat =
            if info.Kind = DirectoryKind then { Kind = VfsScope.Dir; Size = 0L }
            else { Kind = VfsScope.File; Size = info.Size }
        VfsScope.Ok result

// The directory's own entry count bounds the walk, even over damaged links.
let private scopeList (v: Volume) (path: string[]) : VfsScope.ScopeResult<VfsScope.DirEntry[]> =
    match scopeInfo v path with
    | Error e -> VfsScope.Err e
    | Ok (struct (dir, info)) ->
        if info.Kind <> DirectoryKind then VfsScope.Err VfsScope.NotDirectory
        else
            let entries = ResizeArray<VfsScope.DirEntry>()
            let mutable problem : VfsScope.ScopeError option = None
            let mutable cookie = 0L
            let mutable more = true
            while more && problem.IsNone do
                match list v dir cookie scopeListPage with
                | Error e -> problem <- Some (scopeError e)
                | Ok page ->
                    for i = 0 to page.Entries.Count - 1 do
                        let found = page.Entries.[i]
                        match scopeDecode found.Name with
                        | None -> problem <- Some VfsScope.BackendError
                        | Some name ->
                            let entry : VfsScope.DirEntry =
                                if found.Info.Kind = DirectoryKind then { Name = name; Kind = VfsScope.Dir; Size = 0L }
                                else { Name = name; Kind = VfsScope.File; Size = found.Info.Size }
                            entries.Add entry
                    cookie <- page.Next
                    more <- cookie <> 0L
                    let count = int64 entries.Count
                    if count > info.Size || (not more && count <> info.Size) then
                        problem <- Some VfsScope.BackendError
            match problem with
            | Some e -> VfsScope.Err e
            | None -> VfsScope.Ok (entries.ToArray ())

// Only the requested window is allocated, subject to the owner's memory policy.
let private scopeWindow (v: Volume) id (offset: int64) (count: int64) : VfsScope.ScopeResult<byte[]> =
    if count > scopeMaxArray || not (v.Room count) then VfsScope.Err VfsScope.BackendError
    else
        let data = Array.zeroCreate<byte> (int count)
        match read v id offset count (toArray data) with
        | Error e -> VfsScope.Err (scopeError e)
        | Ok n -> if n = count then VfsScope.Ok data else VfsScope.Err VfsScope.BackendError

let private scopeReadFile (v: Volume) (path: string[]) : VfsScope.ScopeResult<byte[]> =
    match scopeFile v path with
    | Error e -> VfsScope.Err e
    | Ok (struct (id, size)) -> scopeWindow v id 0L size

let private scopeReadRange (v: Volume) (path: string[]) (offset: int64) (count: int) : VfsScope.ScopeResult<byte[]> =
    match scopeFile v path with
    | Error e -> VfsScope.Err e
    | Ok (struct (id, size)) ->
        if offset < 0L || count < 0 || offset > size then VfsScope.Err VfsScope.BackendError
        else scopeWindow v id offset (min (int64 count) (size - offset))

let private scopeWriteFile (v: Volume) (path: string[]) (data: byte[]) : VfsScope.ScopeResult<unit> =
    match scopeParent v path VfsScope.IsDirectory with
    | Error e -> VfsScope.Err e
    | Ok dir ->
        match replace v dir (scopeLeaf path) (int64 data.Length) (ofArray data) with
        | Ok _ -> VfsScope.Ok ()
        | Error Exists -> VfsScope.Err VfsScope.IsDirectory
        | Error e -> VfsScope.Err (scopeError e)

// Returns the durable prefix, which is short if a later part failed. Any gap
// beyond the old end stays a hole.
let private scopeWriteRange (v: Volume) (path: string[]) (offset: int64) (data: byte[]) : VfsScope.ScopeResult<int> =
    match scopeFile v path with
    | Error e -> VfsScope.Err e
    | Ok (struct (id, _)) ->
        if offset < 0L || offset > maxInt64 - int64 data.Length then VfsScope.Err VfsScope.BackendError
        else
            match write v id offset (int64 data.Length) (ofArray data) with
            | Ok n -> VfsScope.Ok (int n)
            | Error e -> VfsScope.Err (scopeError e)

let private scopeTruncate (v: Volume) (path: string[]) (size: int64) : VfsScope.ScopeResult<unit> =
    match scopeFile v path with
    | Error e -> VfsScope.Err e
    | Ok (struct (id, _)) ->
        if size < 0L then VfsScope.Err VfsScope.BackendError else scopeDone (truncate v id size)

let private scopeDelete (v: Volume) (path: string[]) : VfsScope.ScopeResult<unit> =
    match scopeParent v path VfsScope.InvalidPath with
    | Error e -> VfsScope.Err e
    | Ok dir ->
        let name = scopeLeaf path
        match lookup v dir name with
        | Error e -> VfsScope.Err (scopeError e)
        | Ok id ->
            match stat v id with
            | Error e -> VfsScope.Err (scopeError e)
            | Ok info -> scopeDone (remove v dir name info.Kind)

let private scopeMkdir (v: Volume) (path: string[]) : VfsScope.ScopeResult<unit> =
    match scopeParent v path VfsScope.AlreadyExists with
    | Error e -> VfsScope.Err e
    | Ok dir ->
        match create v dir (scopeLeaf path) DirectoryKind with
        | Ok _ -> VfsScope.Ok ()
        | Error e -> VfsScope.Err (scopeError e)

// VfsScope moves only files, so a kind conflict means the target is a directory.
let private scopeMove (v: Volume) replacing (oldPath: string[]) (newPath: string[]) : VfsScope.ScopeResult<unit> =
    match scopeParent v oldPath VfsScope.InvalidPath with
    | Error e -> VfsScope.Err e
    | Ok src ->
        match scopeParent v newPath VfsScope.InvalidPath with
        | Error e -> VfsScope.Err e
        | Ok dst ->
            match rename v src dst (scopeLeaf oldPath) (scopeLeaf newPath) replacing with
            | Error Exists when replacing -> VfsScope.Err VfsScope.IsDirectory
            | result -> scopeDone result

// ---- scoped documents -------------------------------------------------------
//
// Each hook resolves, checks and acts within one `run`, so nothing can change
// between the check and the action. A path is only a place to look: the serials
// of the watch found there decide whether it is still the expected object.

// More components than any real path has. Also ends a cycle of damaged links.
let private scopeMaxDepth = 4096

// A failure of the volume takes precedence over the action's own answer.
let private scopeRun (v: Volume) (action: unit -> VfsScope.ScopeResult<'T>) : VfsScope.ScopeResult<'T> =
    match run v true action with
    | Ok result -> result
    | Error e -> VfsScope.Err (scopeError e)

// For everything but publication: no answer once a callback closed the volume.
let private scopeObserve (v: Volume) (action: unit -> VfsScope.ScopeResult<'T>) : VfsScope.ScopeResult<'T> =
    scopeRun v (fun () ->
        let result = action ()
        if not (volumeLive v) then fail v Closed
        result)

// The object `name` in `dir`: 0 = absent, -1 = `dir` is not a directory.
let private scopeChild (v: Volume) (dir: int64) (name: string) : int64 =
    if i32 (node v dir false) 4 <> DirectoryKind then -1L else find v dir (scopeEncode name)

// Like scopeWalk, but inside `run` and with the results of scopeChild.
let private scopeFind (v: Volume) (path: string[]) count : int64 =
    let mutable id = RootId
    let mutable at = 0
    while at < count && id > 0L && healthy v do
        id <- scopeChild v id path.[at]
        at <- at + 1
    id

let private scopeMissing (id: int64) = if id = 0L then VfsScope.NotFound else VfsScope.NotDirectory

let private scopeFindFile (v: Volume) (path: string[]) : Result<int64, VfsScope.ScopeError> =
    let id = scopeFind v path path.Length
    if id <= 0L then Error (scopeMissing id)
    elif i32 (node v id false) 4 <> FileKind then Error VfsScope.IsDirectory
    else Ok id

// The watch of the object at `path` if that is exactly the state `revision`.
let private scopeExpected (v: Volume) (path: string[]) (revision: int64) : Watch option =
    let id = scopeFind v path path.Length
    match findWatch v id with
    | Some w when healthy v && w.Revision = revision -> Some w
    | _ -> None

// Where the watched object is now, from its own parent links. Inside `run`.
let private scopeLocate (v: Volume) (w: Watch) : VfsScope.ScopeResult<string[]> =
    if not w.Attached then VfsScope.Err VfsScope.Changed
    else
        let names = ResizeArray<string>()
        let mutable id = w.Object
        while healthy v && id <> RootId do
            let p = node v id false
            let parent = i64 p 24
            match scopeDecode (Array.sub p 96 (i32 p 44)) with
            | Some name when names.Count < scopeMaxDepth ->
                if scopeChild v parent name <> id then fail v Corrupt
                names.Add name
            | _ -> fail v Corrupt
            id <- parent
        let count = names.Count
        VfsScope.Ok (Array.init count (fun i -> names.[count - 1 - i]))

let private scopeResolve (v: Volume) (w: Watch) : VfsScope.ScopeResult<string[]> =
    scopeObserve v (fun () -> scopeLocate v w)

/// For the trusted owner of a mounted volume: the current absolute path of the
/// regular file whose DocumentStamp has exactly this `revision`, or Changed if
/// there is none any more. A revision is only a lookup key of this mount, never
/// authority: the owner must already have checked session, grant and scope.
let resolveRevision (v: Volume) (revision: int64) : VfsScope.ScopeResult<string[]> =
    scopeObserve v (fun () ->
        let mutable found : Watch option = None
        let mutable b = 0
        while found.IsNone && b < bucketCount do
            found <- v.Watches.[b]
            while found.IsSome && found.Value.Revision <> revision do found <- found.Value.Peer
            b <- b + 1
        match found with
        | Some w when i32 (node v w.Object false) 4 = FileKind -> scopeLocate v w
        | _ -> VfsScope.Err VfsScope.Changed)

let private scopeStamp (v: Volume) (w: Watch) (length: int64) : VfsScope.DocumentStamp =
    { Revision = w.Revision
      Slot = w.Location
      Length = length
      Resolve = (fun () -> scopeResolve v w) }

let private scopeProbe (v: Volume) (path: string[]) : VfsScope.ScopeResult<VfsScope.DocumentStamp> =
    scopeObserve v (fun () ->
        match scopeFindFile v path with
        | Error e -> VfsScope.Err e
        | Ok id ->
            match observe v id with
            | Some w -> VfsScope.Ok (scopeStamp v w (i64 (node v id false) 16))
            | None -> VfsScope.Err VfsScope.BackendError)

// The part of a window that lies within the file `p`.
let private scopeSlice (v: Volume) (p: byte[]) (offset: int64) (count: int) : VfsScope.ScopeResult<byte[]> =
    if offset < 0L || count < 0 then VfsScope.Err VfsScope.InvalidRange
    else
        let size = i64 p 16
        let n = if offset >= size then 0L else min (int64 count) (size - offset)
        if healthy v && (n > scopeMaxArray || not (v.Room n)) then fail v NoMemory
        if not (healthy v) then VfsScope.Err VfsScope.BackendError
        else
            let data = Array.zeroCreate<byte> (int n)
            readPart v p offset n (toArray data)
            VfsScope.Ok data

let private scopeReadRevision (v: Volume) (path: string[]) (stamp: VfsScope.DocumentStamp) (offset: int64) (count: int) : VfsScope.ScopeResult<byte[]> =
    scopeObserve v (fun () ->
        match scopeExpected v path stamp.Revision with
        | Some w -> scopeSlice v (file v w.Object false) offset count
        | None -> VfsScope.Err VfsScope.Changed)

// A released binding is closed. A removed object is Changed, whatever has its id.
let private scopeLive (v: Volume) (w: Watch) (bound: bool ref) (action: byte[] -> VfsScope.ScopeResult<'T>) : VfsScope.ScopeResult<'T> =
    if not bound.Value then VfsScope.Err VfsScope.Closed
    else
        scopeObserve v (fun () ->
            if not w.Attached then VfsScope.Err VfsScope.Changed
            else action (file v w.Object false))

let private scopeOpenLive (v: Volume) (path: string[]) : VfsScope.ScopeResult<VfsScope.LiveFile> =
    scopeObserve v (fun () ->
        match scopeFindFile v path with
        | Error e -> VfsScope.Err e
        | Ok id ->
            match observe v id with
            | None -> VfsScope.Err VfsScope.BackendError
            | Some w ->
                let bound : bool ref = ref true
                let live : VfsScope.LiveFile =
                    { SizeNow = (fun () -> scopeLive v w bound (fun p -> VfsScope.Ok (i64 p 16)))
                      ReadAt = (fun offset count -> scopeLive v w bound (fun p -> scopeSlice v p offset count))
                      Release = (fun () -> bound.Value <- false) }
                VfsScope.Ok live)

let private scopeImport (v: Volume) (path: string[]) (most: int) : VfsScope.ScopeResult<byte[]> =
    scopeObserve v (fun () ->
        match scopeFindFile v path with
        | Error e -> VfsScope.Err e
        | Ok id ->
            let p = file v id false
            if i64 p 16 > int64 most then VfsScope.Err VfsScope.QuotaExceeded
            else scopeSlice v p 0L most)

// Publish `patch` as one transaction. `authorize` may use the volume, so it runs
// first; `live` then guards the write that publishes. A volume closed after that
// write has still committed, hence scopeRun.
let private scopePublish (v: Volume) (live: unit -> bool) (path: string[]) (expected: VfsScope.DocumentStamp option)
                         (patch: VfsScope.DraftPatch) (authorize: unit -> VfsScope.ScopeResult<unit>) : VfsScope.ScopeResult<VfsScope.DocumentStamp> =
    let publish () = commitWhen v (fun () -> volumeLive v && live ())
    match authorize () with
    | VfsScope.Err e -> VfsScope.Err e
    | VfsScope.Ok () ->
        scopeRun v (fun () ->
            match expected with
            | Some stamp ->
                match scopeExpected v path stamp.Revision with
                // Approval to replace a file also covers its place.
                | Some w when not patch.IsSave || w.Location = stamp.Slot ->
                    stagePatch v (file v w.Object true) patch
                    if publish () then touchWatch v w.Object
                    VfsScope.Ok (scopeStamp v w patch.FinalLength)
                | _ -> VfsScope.Err VfsScope.Conflict
            | None when path.Length = 0 -> VfsScope.Err VfsScope.IsDirectory
            | None ->
                let name = path.[path.Length - 1]
                let dir = scopeFind v path (path.Length - 1)
                let existing = if dir > 0L then scopeChild v dir name else 0L
                if dir <= 0L then VfsScope.Err (scopeMissing dir)
                elif existing > 0L then VfsScope.Err VfsScope.Conflict
                elif existing < 0L then VfsScope.Err VfsScope.NotDirectory
                else
                    // Charged now: nothing may fail once the file is published.
                    chargeWatch v
                    let p = make v dir (scopeEncode name) FileKind true
                    let id = i64 p 8
                    stagePatch v p patch
                    if publish () then VfsScope.Ok (scopeStamp v (addWatch v id) patch.FinalLength)
                    else VfsScope.Err VfsScope.BackendError)

// The watches of the root and of every directory of `path`, in that order. Inside
// `run`; incomplete only after a failure.
let private scopeDirectories (v: Volume) (path: string[]) : Result<ResizeArray<Watch>, VfsScope.ScopeError> =
    let watches = ResizeArray<Watch>()
    let mutable problem : VfsScope.ScopeError option = None
    let mutable id = RootId
    while watches.Count <= path.Length && healthy v && problem.IsNone do
        if watches.Count > 0 then id <- scopeChild v id path.[watches.Count - 1]
        if id <= 0L then problem <- Some (scopeMissing id)
        elif i32 (node v id false) 4 <> DirectoryKind then problem <- Some VfsScope.NotDirectory
        else
            match observe v id with
            | Some w -> watches.Add w
            | None -> ()
    match problem with
    | Some e -> Error e
    | None -> Ok watches

// Pin every directory of `path`. The root can be neither moved nor removed. The
// result is pure: it holds until one of them is, even if it later moves back.
let private scopeAnchor (v: Volume) (path: string[]) : VfsScope.ScopeResult<unit -> bool> =
    scopeObserve v (fun () ->
        match scopeDirectories v path with
        | Error e -> VfsScope.Err e
        | Ok watches ->
            let places = Array.init watches.Count (fun i -> watches.[i].Location)
            VfsScope.Ok (fun () ->
                let mutable i = 0
                while i < watches.Count && watches.[i].Attached && watches.[i].Location = places.[i] do i <- i + 1
                i = watches.Count && volumeLive v))

/// For the trusted owner of a mounted volume: a stamp of the directory at an
/// already validated `path`. It is the newest Location of the root and of every
/// directory on the path. Whatever is moved or created there later gets a newer
/// one, so for the same path an equal stamp means the same directories, never
/// moved in between. Changes to their other entries do not affect it. Stamps of
/// different paths are not comparable.
let directoryStamp (v: Volume) (path: string[]) : VfsScope.ScopeResult<int64> =
    scopeObserve v (fun () ->
        match scopeDirectories v path with
        | Error e -> VfsScope.Err e
        | Ok watches ->
            let mutable newest = 0L
            for i = 0 to watches.Count - 1 do newest <- max newest watches.[i].Location
            VfsScope.Ok newest)

/// The document hooks of one session. `live` guards the write that publishes.
/// Paths must be validated, and calls serialized by the owner of the volume.
let documentHooks (v: Volume) (live: unit -> bool) : VfsScope.DocumentHooks =
    let all : VfsScope.DocumentCapabilities =
        { OpenFile = true
          ImportBlob = true
          ReadDocument = true
          EditDocument = true
          CreateTarget = true
          ReplaceTarget = true }
    { Capabilities = (fun _ -> all)
      Probe = (fun path -> scopeProbe v path)
      ReadRevision = (fun path stamp offset count -> scopeReadRevision v path stamp offset count)
      Publish = (fun path expected patch authorize -> scopePublish v live path expected patch authorize)
      OpenLive = (fun path -> scopeOpenLive v path)
      Import = (fun path most -> scopeImport v path most) }

/// Expose an activated volume through scoped grants. Grants die once the volume
/// is closed, its device is revoked, or the outcome of a transaction is unknown.
/// Calls through the provider are calls on the volume: the same owner must
/// serialize them.
let provider (volume: Volume) : VfsScope.Provider =
    let store : VfsScope.BackingStore =
        { Stat = (fun path -> scopeStat volume path)
          List = (fun path -> scopeList volume path)
          ReadFile = (fun path -> scopeReadFile volume path)
          WriteFile = (fun path data -> scopeWriteFile volume path data)
          Delete = (fun path -> scopeDelete volume path)
          Mkdir = (fun path -> scopeMkdir volume path) }
    let flush () =
        match sync volume with
        | Ok () -> true
        | Error _ -> false
    VfsScope.createDurableProvider
        store
        (fun src dst -> scopeMove volume false src dst)
        (fun path size -> scopeTruncate volume path size)
        (fun path offset count -> scopeReadRange volume path offset count)
        (fun path offset data -> scopeWriteRange volume path offset data)
        (fun src dst -> scopeMove volume true src dst)
        flush
    |> VfsScope.withLiveness (fun () -> volumeLive volume)
    |> VfsScope.withSessionDocumentHooks (documentHooks volume)
    |> VfsScope.withDirectoryAnchor (fun path -> scopeAnchor volume path)

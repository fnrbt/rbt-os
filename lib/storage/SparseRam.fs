module SparseRam

// A volatile 512-byte block device over sparse 4 KiB pages. Unwritten sectors
// read as zero. A page is allocated by its first nonzero write and counts
// against a fixed budget until the store is wiped; a write that would exceed
// the budget fails and changes nothing. One owner uses a store at a time.
let SectorBytes = 512
let PageBytes = 4096
let private SectorsPerPage = 8
let MaxBudgetPages = 32768 // 128 MiB of data

// Every array is sized by the budget, never by the advertised capacity.
type private Store = {
    Pages: byte[][]        // allocated pages, in order of first write
    Keys: int64[]          // the page number held by each allocated page
    Zero: byte[]           // one page, never written
    Index: int[]           // open addressing by page number: slot + 1, 0 = empty
    mutable Used: int
    mutable Live: bool
}

// At least half the index is empty, so a probe always ends.
let private find (store: Store) (page: int64) : int =
    let mask = store.Index.Length - 1
    let mutable at = int ((page ^^^ (page >>> 20)) &&& int64 mask)
    while store.Index.[at] <> 0 && store.Keys.[store.Index.[at] - 1] <> page do
        at <- (at + 1) &&& mask
    at

let private isZero (data: byte[]) : bool =
    let mutable i = 0
    while i < data.Length && data.[i] = 0uy do i <- i + 1
    i = data.Length

let private check (store: Store) (sectors: int64) (sector: int64) (data: byte[]) : BlockClient.BlockError option =
    if not store.Live then Some BlockClient.Revoked
    elif sector < 0L || sector >= sectors then Some BlockClient.OutOfBounds
    elif data.Length <> SectorBytes then Some BlockClient.InvalidArg
    else None

let private pageOf (sector: int64) : int64 = sector / int64 SectorsPerPage
let private offsetOf (sector: int64) : int = int (sector % int64 SectorsPerPage) * SectorBytes

let private read (store: Store) (sectors: int64) (sector: int64) (data: byte[]) : Result<unit, BlockClient.BlockError> =
    match check store sectors sector data with
    | Some error -> Error error
    | None ->
        let slot = store.Index.[find store (pageOf sector)] - 1
        if slot < 0 then Array.blit store.Zero 0 data 0 SectorBytes
        else Array.blit store.Pages.[slot] (offsetOf sector) data 0 SectorBytes
        Ok ()

let private write (store: Store) (sectors: int64) (sector: int64) (data: byte[]) : Result<unit, BlockClient.BlockError> =
    match check store sectors sector data with
    | Some error -> Error error
    | None ->
        let page = pageOf sector
        let at = find store page
        let slot = store.Index.[at] - 1
        if slot >= 0 then
            Array.blit data 0 store.Pages.[slot] (offsetOf sector) SectorBytes
            Ok ()
        elif isZero data then Ok ()
        elif store.Used >= store.Pages.Length then Error BlockClient.IoError
        else
            let bytes = Array.zeroCreate<byte> PageBytes
            Array.blit data 0 bytes (offsetOf sector) SectorBytes
            store.Pages.[store.Used] <- bytes
            store.Keys.[store.Used] <- page
            store.Used <- store.Used + 1
            store.Index.[at] <- store.Used
            Ok ()

// Revoke before clearing. Later calls find the store already dead.
let private wipe (store: Store) : unit =
    if store.Live then
        store.Live <- false
        let none = Array.zeroCreate<byte> 0
        let mutable i = 0
        while i < store.Used do
            Array.blit store.Zero 0 store.Pages.[i] 0 PageBytes
            store.Pages.[i] <- none
            store.Keys.[i] <- 0L
            i <- i + 1
        i <- 0
        while i < store.Index.Length do
            store.Index.[i] <- 0
            i <- i + 1
        store.Used <- 0

/// The device and its idempotent revoke-and-wipe. None for an empty device or
/// a budget outside 1..MaxBudgetPages.
let create (sectors: int64) (budgetPages: int) : (BlockClient.Device * (unit -> unit)) option =
    if sectors <= 0L || budgetPages <= 0 || budgetPages > MaxBudgetPages then None
    else
        // A small device never needs its whole budget.
        let needed = (sectors - 1L) / int64 SectorsPerPage + 1L
        let pages = if needed < int64 budgetPages then int needed else budgetPages
        let mutable size = 2
        while size < pages * 2 do size <- size * 2
        let store =
            { Pages = Array.zeroCreate<byte[]> pages
              Keys = Array.zeroCreate<int64> pages
              Zero = Array.zeroCreate<byte> PageBytes
              Index = Array.zeroCreate<int> size
              Used = 0
              Live = true }
        let device: BlockClient.Device =
            { Capacity = sectors
              BlockSize = SectorBytes
              Writable = true
              IsLive = fun () -> store.Live
              Read = fun sector data -> read store sectors sector data
              Write = fun sector data -> write store sectors sector data
              Flush = fun () -> if store.Live then Ok () else Error BlockClient.Revoked }
        Some (device, fun () -> wipe store)

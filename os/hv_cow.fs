[<AutoOpen>]
module HvCow

// On disk: one header sector, then raw sectors (base) or a packed allocation
// log followed by eight sectors per slot (overlay). A log record is
// (generation, logical cluster + 1), two little-endian words. Within a
// generation live records form a dense prefix; old slots are unreachable.
// Require atomic logical-sector writes from the backing block device.
module Cow =
    let Sector = sectorBytes
    let private Cluster = 8
    let ScratchBytes = Cluster * Sector
    let private RecordsPerSector = int Sector / 8
    let private MaxSectors = 1048576L // 512 MiB, at most 512 KiB of RAM index

    type Io = {
        ReadBase: int64 -> int -> int -> int<bytes> -> bool
        ReadOverlay: int64 -> int -> int -> int<bytes> -> bool
        WriteOverlay: int64 -> int -> int -> int<bytes> -> bool
        FlushOverlay: unit -> bool
        GetWord: int -> int<bytes> -> int
        PutWord: int -> int<bytes> -> int -> unit
        Copy: int -> int<bytes> -> int -> int<bytes> -> int<bytes> -> bool
    }

    type private Layout =
        { Sectors: int64; Clusters: int; Slots: int; DataLba: int64; Generation: int }

    type View =
        private { Layout: Layout; Io: Io; Scratch: int; Map: int[]
                  mutable Next: int; mutable Faulted: bool }

    let private layout (io: Io) baseBlocks overlayBlocks scratch =
        let get offset = io.GetWord scratch offset
        let sectors = baseBlocks - 1L
        if sectors <= 0L || sectors > MaxSectors ||
           not (io.ReadBase 0L 1 scratch 0<bytes>) ||
           get 0<bytes> <> 0x42435346 || get 4<bytes> <> 0x31455341 ||
           int64 (get 24<bytes>) <> sectors then None
        else
            let a = get 8<bytes>
            let b = get 12<bytes>
            let c = get 16<bytes>
            let d = get 20<bytes>
            if not (io.ReadOverlay 0L 1 scratch 0<bytes>) ||
               get 0<bytes> <> 0x43435346 || get 4<bytes> <> 0x3130574F ||
               get 8<bytes> <> a || get 12<bytes> <> b ||
               get 16<bytes> <> c || get 20<bytes> <> d ||
               int64 (get 24<bytes>) <> sectors then None
            else
                let clusters = (int sectors + Cluster - 1) / Cluster
                let slots = get 28<bytes>
                let generation = get 32<bytes>
                if slots <= 0 || slots > clusters ||
                   generation <= 0 || generation > 0x7FFFFFFF ||
                   get 36<bytes> <> (0x7FFFFFFF ^^^ generation) then None
                else
                    let dataLba = 1L + int64 ((slots + RecordsPerSector - 1) / RecordsPerSector)
                    if dataLba + int64 (slots * Cluster) <> overlayBlocks then None
                    else Some { Sectors = sectors; Clusters = clusters; Slots = slots
                                DataLba = dataLba; Generation = generation }

    let openView io baseBlocks overlayBlocks scratch =
        match layout io baseBlocks overlayBlocks scratch with
        | None -> None
        | Some layout ->
            let map = Array.zeroCreate<int> layout.Clusters
            let mutable next = 0
            let mutable slot = 0
            let mutable ok = true
            while slot < layout.Slots && ok do
                let sector = 1L + int64 (slot / RecordsPerSector)
                let count = min Cluster (int (layout.DataLba - sector))
                if not (io.ReadOverlay sector count scratch 0<bytes>) then ok <- false
                else
                    let stop = min layout.Slots (slot + count * RecordsPerSector)
                    let mutable off = 0<bytes>
                    while slot < stop && ok do
                        let generation = io.GetWord scratch off
                        if generation < 0 || generation > layout.Generation then ok <- false
                        elif generation = layout.Generation then
                            let logical = io.GetWord scratch (off + 4<bytes>)
                            if slot <> next || logical <= 0 || logical > layout.Clusters ||
                               map.[logical - 1] <> 0 then ok <- false
                            else
                                map.[logical - 1] <- slot + 1
                                next <- next + 1
                        slot <- slot + 1
                        off <- off + 8<bytes>
            if ok then Some { Layout = layout; Io = io; Scratch = scratch; Map = map
                              Next = next; Faulted = false }
            else None

    // The caller owns the backing and has not opened any view of this
    // overlay. Advancing one sector drops the whole old log atomically;
    // don't erase data in place or modify the base or any peer's partition.
    let rollback io baseBlocks overlayBlocks scratch =
        match layout io baseBlocks overlayBlocks scratch with
        | Some layout when layout.Generation < 0x7FFFFFFF ->
            let generation = layout.Generation + 1
            io.PutWord scratch 32<bytes> generation
            io.PutWord scratch 36<bytes> (0x7FFFFFFF ^^^ generation)
            io.WriteOverlay 0L 1 scratch 0<bytes> && io.FlushOverlay ()
        | _ -> false

    let capacity (view: View) = view.Layout.Sectors

    let private fits (view: View) sector count =
        not view.Faulted && count > 0 && sector >= 0L &&
        sector < view.Layout.Sectors && int64 count <= view.Layout.Sectors - sector

    let private slotLba (view: View) index = view.Layout.DataLba + int64 ((index - 1) * Cluster)

    let read (view: View) sector count stage =
        if not (fits view sector count) then false
        else
            let stop = int sector + count
            let mutable pos = int sector
            let mutable ok = true
            while pos < stop && ok do
                let cluster = pos / Cluster
                let index = view.Map.[cluster]
                let mutable last = min stop ((cluster + 1) * Cluster)
                let mutable same = true
                // Coalesce untouched base runs, or physically adjacent slots.
                while last < stop && same do
                    let next = last / Cluster
                    let expected = if index = 0 then 0 else index + next - cluster
                    if view.Map.[next] = expected then last <- min stop (last + Cluster)
                    else same <- false
                let off = (pos - int sector) * Sector
                ok <-
                    if index = 0 then view.Io.ReadBase (1L + int64 pos) (last - pos) stage off
                    else view.Io.ReadOverlay (slotLba view index + int64 (pos % Cluster)) (last - pos) stage off
                pos <- last
            ok

    let private publish (view: View) cluster =
        let io = view.Io
        let sector = 1L + int64 (view.Next / RecordsPerSector)
        let off = (view.Next % RecordsPerSector) * 8<bytes>
        if not (io.ReadOverlay sector 1 view.Scratch 0<bytes>) then false
        else
            io.PutWord view.Scratch off view.Layout.Generation
            io.PutWord view.Scratch (off + 4<bytes>) (cluster + 1)
            if io.WriteOverlay sector 1 view.Scratch 0<bytes> then
                view.Next <- view.Next + 1
                view.Map.[cluster] <- view.Next
                true
            else
                // Publication may have reached media despite a failed reply.
                // Only reopening can determine whether this slot is live.
                view.Faulted <- true
                false

    let write (view: View) sector count stage =
        if not (fits view sector count) then false
        else
            let first = int sector / Cluster
            let stop = int sector + count
            let last = (stop - 1) / Cluster
            let mutable needed = 0
            for cluster in first .. last do
                if view.Map.[cluster] = 0 then needed <- needed + 1
            if needed > view.Layout.Slots - view.Next then false
            else
                let io = view.Io
                let mutable pos = int sector
                let mutable ok = true
                while pos < stop && ok do
                    let cluster = pos / Cluster
                    let within = pos % Cluster
                    let n = min (stop - pos) (Cluster - within)
                    let off = (pos - int sector) * Sector
                    let index = view.Map.[cluster]
                    if index <> 0 then
                        ok <- io.WriteOverlay (slotLba view index + int64 within) n stage off
                    else
                        let lba = slotLba view (view.Next + 1)
                        let start = pos - within
                        let span = min Cluster (int view.Layout.Sectors - start)
                        let dataWritten =
                            if within = 0 && n = span then io.WriteOverlay lba span stage off
                            else
                                io.ReadBase (1L + int64 start) span view.Scratch 0<bytes> &&
                                io.Copy view.Scratch (within * Sector) stage off (n * Sector) &&
                                io.WriteOverlay lba span view.Scratch 0<bytes>
                        // Never publish a pointer to data that can still be
                        // lost independently of its map entry.
                        ok <- dataWritten && io.FlushOverlay () && publish view cluster
                    pos <- pos + n
                ok

    let flush (view: View) = not view.Faulted && view.Io.FlushOverlay ()

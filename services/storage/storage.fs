[<AutoOpen>]
module Storage

open BlockCache

// ============================================================================
// Storage bring-up + FAT32 volume access on bdev handles (track V).
//
// storageInit (kernel, before the scheduler): probe NVMe + AHCI controllers,
// spawn their driver processes and one storage manager process. The manager
// scans every block device (GPT / MBR / raw FAT32), reads the boot image
// from each ESP, and runs the self-tests only on partitions we created for
// testing (GPT name FSCTEST-FAT / FSCTEST-JFS / FSCTEST-RAW, or a raw disk
// whose FAT32 label is FSCTEST). Everything else is mounted read-only.
//
// FAT32 here (unlike fat32.fs) is multi-sector, multi-process safe (one
// volume lock around allocation/directory updates), extends directories,
// and keeps FSInfo consistent (free count invalidated), so host fsck.fat
// accepts what we write.
// ============================================================================

// ---------------------------------------------------------------------------
// Per-process client context (fc page): handle + DMA buffers
// ---------------------------------------------------------------------------
let FC_H = 0
let FC_A = 8          // FAT sector buffer (cached)
let FC_B = 16         // directory sector buffer
let FC_CHUNK = 24     // 128 KiB DMA chunk
let FC_CSEC = 32      // cached FAT sector number in A (-1 none)
let FC_FCLUS = 40     // dirLookup results
let FC_FSIZE = 48
let FC_FATTR = 56
let FC_SLOTSEC = 64   // dirFindSlot results
let FC_SLOTOFF = 72
let FC_LIST = 80      // listing page
let FC_C = 88         // second FAT buffer (alloc link)
let FC_CHUNKM = 96    // chunk buffer handle
let FC_AM = 104
let FC_BM = 112
let FC_CM = 120
let fcChunkBytes = 131072

let fcGet (fc: KPtr) (off: int) = int (kRd64 fc (off * 1<bytes>))
let fcSet (fc: KPtr) (off: int) (v: int) = kWr64 fc (off * 1<bytes>) (int64 v)
let fcGet64 (fc: KPtr) (off: int) = kRd64 fc (off * 1<bytes>)
let fcSet64 (fc: KPtr) (off: int) (v: int64) = kWr64 fc (off * 1<bytes>) v
let fcPtr (fc: KPtr) (off: int) = kRdPtr fc (off * 1<bytes>)

let fcClose (fc: KPtr) =
    let a = fcGet fc FC_AM
    let b = fcGet fc FC_BM
    let c = fcGet fc FC_CM
    let chunk = fcGet fc FC_CHUNKM
    let list = fcPtr fc FC_LIST
    if a <> 0 then bdevBufFree a
    if b <> 0 then bdevBufFree b
    if c <> 0 then bdevBufFree c
    if chunk <> 0 then bdevBufFree chunk
    if not (kIsNull list) then pageFreeK list
    bdevClose (fcGet fc FC_H)
    pageFreeK fc

let private fcOpenHandle h needsWriteScratch =
    if h = 0 then kptrNull
    else
        let fc = pageAllocK ()
        if kIsNull fc then
            bdevClose h
            kptrNull
        else
            kZero fc 4096<bytes>
            fcSet fc FC_H h
            let a = bdevBufAlloc 512
            let b = bdevBufAlloc 512
            let c = if needsWriteScratch then bdevBufAlloc 512 else 0
            let ch = bdevBufAlloc fcChunkBytes
            let list = if needsWriteScratch then pageAllocK () else kptrNull
            fcSet fc FC_AM a
            fcSet fc FC_BM b
            fcSet fc FC_CM c
            fcSet fc FC_CHUNKM ch
            kWrPtr fc (FC_LIST * 1<bytes>) list
            if a = 0 || b = 0 || ch = 0 || (needsWriteScratch && (c = 0 || kIsNull list)) then
                fcClose fc
                kptrNull
            else
                kWrPtr fc (FC_A * 1<bytes>) (bufAddrK (bufH a))
                kWrPtr fc (FC_B * 1<bytes>) (bufAddrK (bufH b))
                if c <> 0 then kWrPtr fc (FC_C * 1<bytes>) (bufAddrK (bufH c))
                kWrPtr fc (FC_CHUNK * 1<bytes>) (bufAddrK (bufH ch))
                fcSet fc FC_CSEC -1
                fc

let fcOpen (pi: int) = fcOpenHandle (bdevOpen pi) true
let fcOpenReadGrant grants index = fcOpenHandle (bdevOpenReadGrant grants index) false

let fcH (fc: KPtr) = fcGet fc FC_H

// ---------------------------------------------------------------------------
// FAT32 volume (shared page, one per mounted partition)
// ---------------------------------------------------------------------------
let FV_SPC = 0
let FV_FAT = 8
let FV_NFATS = 16
let FV_FATSZ = 24
let FV_DATA = 32
let FV_ROOT = 40
let FV_NCLUS = 48
let FV_HINT = 56
let FV_LOCK = 64
let FV_FSINFO = 72
let FV_WR = 80
let FV_CBYTES = 96

let fvGet (v: KPtr) (off: int) = int (kRd64 v (off * 1<bytes>))
let fvSet (v: KPtr) (off: int) (x: int) = kWr64 v (off * 1<bytes>) (int64 x)
let fvGet64 (v: KPtr) (off: int) = kRd64 v (off * 1<bytes>)
let fvSet64 (v: KPtr) (off: int) (x: int64) = kWr64 v (off * 1<bytes>) x

// I/O can sleep while holding the volume. Protect only the FIFO links
// with the spin lock, handing ownership straight to the next process.
let private fvHead = 104<bytes>
let private fvTail = 108<bytes>
let private fvNext pid = 112<bytes> + pid * 4<bytes>

let fvLock (v: KPtr) =
    let pid = getMyPid ()
    let lock = kAdd v (FV_LOCK * 1<bytes>)
    spinLockK lock
    let tail = kRd32 v fvTail
    kWr32 v (fvNext pid) 0
    kWr32 v fvTail pid
    if tail = 0 then kWr32 v fvHead pid
    else kWr32 v (fvNext tail) pid
    spinUnlockK lock
    if tail <> 0 then
        Proc.waitUntil (fun () -> kRd32 v fvHead = pid) deadlineNever |> ignore

let fvUnlock (v: KPtr) =
    let lock = kAdd v (FV_LOCK * 1<bytes>)
    spinLockK lock
    let next = kRd32 v (fvNext (kRd32 v fvHead))
    kWr32 v fvHead next
    if next = 0 then kWr32 v fvTail 0
    spinUnlockK lock
    if next <> 0 then rtSignalWaiter next

let fatEoc = 0x0FFFFFF8
let fatMask = 0x0FFFFFFF

let clusSec (v: KPtr) (cl: int) = fvGet64 v FV_DATA + int64 (cl - 2) * int64 (fvGet v FV_SPC)

// FAT sector I/O
let fatReadSec (v: KPtr) (fc: KPtr) (sec: int) (buf: KPtr) =
    bdevRead512K64 (fcH fc) (fvGet64 v FV_FAT + int64 sec) buf

let fatWriteSec (v: KPtr) (fc: KPtr) (sec: int) (buf: KPtr) =
    let mutable st = 0
    let mutable k = 0
    while k < fvGet v FV_NFATS && st = 0 do
        st <- bdevWrite512K64 (fcH fc) (fvGet64 v FV_FAT + int64 k * fvGet64 v FV_FATSZ + int64 sec) buf
        k <- k + 1
    st

// FAT entry via the per-process cache (chains of finished files only)
let fatGet (v: KPtr) (fc: KPtr) (cl: int) =
    let sec = cl / 128
    let a = fcPtr fc FC_A
    let ok =
        if fcGet fc FC_CSEC = sec then 0
        else
            let st = fatReadSec v fc sec a
            fcSet fc FC_CSEC (if st = 0 then sec else -1)
            st
    if ok <> 0 then fatEoc
    else kRd32 a ((cl - sec * 128) * 4 * 1<bytes>) &&& fatMask

// Read-modify-write one FAT entry (uncached; caller holds the lock)
let fatSetEntry (v: KPtr) (fc: KPtr) (cl: int) (value: int) =
    let sec = cl / 128
    let c = fcPtr fc FC_C
    let st = fatReadSec v fc sec c
    if st <> 0 then st
    else
        let e = kAdd c ((cl - sec * 128) * 4 * 1<bytes>)
        kWr32 e 0<bytes> ((kRd32 e 0<bytes> &&& (0xF <<< 28)) ||| (value &&& fatMask))
        fatWriteSec v fc sec c

// Allocate a chain of n clusters linked after `prev` (0 = new chain).
// Caller holds the lock. Returns first cluster or 0.
let fatAllocChain (v: KPtr) (fc: KPtr) (n: int) (prev0: int) =
    let a = fcPtr fc FC_A
    fcSet fc FC_CSEC -1
    let ncl = fvGet v FV_NCLUS + 2
    let mutable need = n
    let mutable first = 0
    let mutable prev = prev0
    let mutable sec = fvGet v FV_HINT / 128
    let mutable fail = 0
    let mutable wrapped = 0
    while need > 0 && fail = 0 do
        if sec * 128 >= ncl then
            if wrapped = 1 then fail <- 1
            else
                wrapped <- 1
                sec <- 0
        if fail = 0 then
            if fatReadSec v fc sec a <> 0 then fail <- 1
            else
                let mutable changed = 0
                let mutable i = 0
                while i < 128 && need > 0 do
                    let cl = sec * 128 + i
                    let e = kAdd a (i * 4 * 1<bytes>)
                    if cl >= 2 && cl < ncl && (kRd32 e 0<bytes> &&& fatMask) = 0 then
                        kWr32 e 0<bytes> ((kRd32 e 0<bytes> &&& (0xF <<< 28)) ||| fatMask)
                        if prev <> 0 then
                            if prev / 128 = sec then
                                let pe = kAdd a ((prev - sec * 128) * 4 * 1<bytes>)
                                kWr32 pe 0<bytes> ((kRd32 pe 0<bytes> &&& (0xF <<< 28)) ||| cl)
                            elif fatSetEntry v fc prev cl <> 0 then fail <- 1
                        if first = 0 then first <- cl
                        prev <- cl
                        need <- need - 1
                        changed <- 1
                    i <- i + 1
                if changed = 1 then
                    if fatWriteSec v fc sec a <> 0 then fail <- 1
                if need > 0 then sec <- sec + 1
    fcSet fc FC_CSEC -1
    if fail = 1 then 0
    else
        fvSet v FV_HINT (prev + 1)
        first

// Iterate the runs of contiguous clusters of a chain covering `bytes`.
// f sector byteCount byteOffset -> status. Runs are at most 128 KiB.
let fatRuns (v: KPtr) (fc: KPtr) (clus: int) (bytes: int64) (f: int64 -> int -> int64 -> int) =
    // Finished chains are immutable, but a cached FAT sector can also hold
    // entries allocated by another client since our last traversal.
    fcSet fc FC_CSEC -1
    let cb = fvGet v FV_CBYTES
    let mutable cur = clus
    let mutable left = bytes
    let mutable off = 0L
    let mutable st = 0
    while left > 0L && st = 0 do
        if cur < 2 || cur >= fatEoc then
            putS "[FAT] chain ends early: first="
            putd clus
            putS " at="
            putd cur
            putS " left="
            putxL left
            putS " of "
            putxL bytes
            nl ()
            st <- -10
        else
            let start = cur
            let mutable run = 1
            let mutable next = fatGet v fc cur
            while next = cur + 1 && (run + 1) * cb <= fcChunkBytes && int64 (run * cb) < left do
                cur <- next
                run <- run + 1
                next <- fatGet v fc cur
            let n = if int64 (run * cb) < left then run * cb else int left
            st <- f (clusSec v start) n off
            left <- left - int64 n
            off <- off + int64 n
            cur <- next
            yield_ ()
    st

// ---------------------------------------------------------------------------
// Directories (root or any directory cluster); 8.3 names, 11 bytes
// ---------------------------------------------------------------------------
let fatNameEq (e: KPtr) (name: KPtr) =
    let mutable ok = 1
    let mutable i = 0
    while i < 11 && ok = 1 do
        if kRd8 e (i * 1<bytes>) <> kRd8 name (i * 1<bytes>) then ok <- 0
        i <- i + 1
    ok

// Visit every directory sector: f sectorLba buf -> 0 continue, 1 stop.
// Returns 1 if stopped by f, 0 at end of directory, <0 on error.
let dirSectors (v: KPtr) (fc: KPtr) (dirClus: int) (f: int64 -> KPtr -> int) =
    let b = fcPtr fc FC_B
    let spc = fvGet v FV_SPC
    let mutable cl = dirClus
    let mutable r = 0
    let mutable fin = 0
    while fin = 0 do
        if cl < 2 || cl >= fatEoc then fin <- 1
        else
            let mutable s = 0
            while s < spc && fin = 0 do
                let lba = clusSec v cl + int64 s
                if bdevRead512K64 (fcH fc) lba b <> 0 then
                    r <- -1
                    fin <- 1
                else
                    let x = f lba b
                    if x <> 0 then
                        r <- x
                        fin <- 1
                s <- s + 1
            if fin = 0 then
                fcSet fc FC_CSEC -1
                cl <- fatGet v fc cl
    r

// Scan one directory sector for name; 1 = found (sets FC_F*), 2 = end marker
let dirScanSec (fc: KPtr) (b: KPtr) (name: KPtr) =
    let mutable r = 0
    let mutable o = 0
    while o < 512 && r = 0 do
        let e = kAdd b (o * 1<bytes>)
        let b0 = kRd8 e 0<bytes>
        if b0 = 0 then r <- 2
        elif b0 <> 0xE5 && (kRd8 e 11<bytes> &&& 0x08) = 0 && fatNameEq e name = 1 then
            fcSet fc FC_FCLUS ((kRd16 e 20<bytes> <<< 16) ||| kRd16 e 26<bytes>)
            fcSet64 fc FC_FSIZE (u32ToI64 (kRd32 e 28<bytes>))
            fcSet fc FC_FATTR (kRd8 e 11<bytes>)
            r <- 1
        o <- o + 32
    r

let dirLookup (v: KPtr) (fc: KPtr) (dirClus: int) (name: KPtr) =
    let r = dirSectors v fc dirClus (fun _ b -> dirScanSec fc b name)
    if r = 1 then 1 else 0

// Free slot search: sets FC_SLOTSEC/OFF; returns 1 if found
let dirSlotSec (fc: KPtr) (lba: int64) (b: KPtr) =
    let mutable r = 0
    let mutable o = 0
    while o < 512 && r = 0 do
        let b0 = kRd8 b (o * 1<bytes>)
        if b0 = 0 || b0 = 0xE5 then
            fcSet64 fc FC_SLOTSEC lba
            fcSet fc FC_SLOTOFF o
            r <- 1
        o <- o + 32
    r

// Last cluster of a chain
let fatLast (v: KPtr) (fc: KPtr) (cl0: int) =
    let mutable cl = cl0
    let mutable next = fatGet v fc cl
    while next >= 2 && next < fatEoc do
        cl <- next
        next <- fatGet v fc cl
    cl

// Zero all sectors of a cluster (used for new directory clusters)
let fatZeroClus (v: KPtr) (fc: KPtr) (cl: int) =
    let ch = fcPtr fc FC_CHUNK
    let cb = fvGet v FV_CBYTES
    kZero ch (cb * 1<bytes>)
    bdevWrite512N64 (fcH fc) (clusSec v cl) (cb / 512) (fcGet fc FC_CHUNKM) 0

// Find (or make, by extending the directory) a free entry slot. Lock held.
let dirFindSlot (v: KPtr) (fc: KPtr) (dirClus: int) =
    let r = dirSectors v fc dirClus (fun lba b -> dirSlotSec fc lba b)
    if r = 1 then 1
    elif r < 0 then 0
    else
        fcSet fc FC_CSEC -1
        let last = fatLast v fc dirClus
        // Initialize and commit the new cluster before it is reachable
        // as part of the directory.
        let nc = fatAllocChain v fc 1 0
        if nc = 0 then 0
        elif fatZeroClus v fc nc <> 0 || bdevFlush (fcH fc) <> 0 then 0
        elif fatSetEntry v fc last nc <> 0 then 0
        else
            fcSet64 fc FC_SLOTSEC (clusSec v nc)
            fcSet fc FC_SLOTOFF 0
            1

// Fixed timestamp 2026-12-14 12:00:00
let fatDate = ((2026 - 1980) <<< 9) ||| (12 <<< 5) ||| 14
let fatTime = 12 <<< 11

let dirWriteEnt (v: KPtr) (fc: KPtr) (name: KPtr) (clus: int) (size: int) (attr: int) =
    let b = fcPtr fc FC_B
    let lba = fcGet64 fc FC_SLOTSEC
    let st = bdevRead512K64 (fcH fc) lba b
    if st <> 0 then st
    else
        let e = kAdd b (fcGet fc FC_SLOTOFF * 1<bytes>)
        kZero e 32<bytes>
        kCopy e name 11<bytes>
        kWr8 e 11<bytes> attr
        kWr16 e 14<bytes> fatTime
        kWr16 e 16<bytes> fatDate
        kWr16 e 18<bytes> fatDate
        kWr16 e 20<bytes> ((clus >>> 16) &&& 0xFFFF)
        kWr16 e 22<bytes> fatTime
        kWr16 e 24<bytes> fatDate
        kWr16 e 26<bytes> (clus &&& 0xFFFF)
        kWr32 e 28<bytes> size
        bdevWrite512K64 (fcH fc) lba b

// ---------------------------------------------------------------------------
// Mount
// ---------------------------------------------------------------------------
// FSInfo: invalidate free count / next-free hint (we don't track them)
let fatFsInfoInvalidate (v: KPtr) (fc: KPtr) =
    let s = fvGet64 v FV_FSINFO
    if s > 0L then
        let b = fcPtr fc FC_B
        if bdevRead512K64 (fcH fc) s b = 0 then
            let sig1 = (0x4161 <<< 16) ||| 0x5252   // "RRaA"
            if kRd32 b 0<bytes> = sig1 then
                kWr32 b 488<bytes> -1
                kWr32 b 492<bytes> -1
                let _ = bdevWrite512K64 (fcH fc) s b
                ()

let fatBpsOk (bps: int) = if bps = 512 || bps = 1024 || bps = 2048 || bps = 4096 then 1 else 0

// All volume geometry is kept in 512-byte units (k = bytesPerSector / 512),
// so 4Kn volumes work through the same 512-byte sector view.
let fatMountReadOnly (fc: KPtr) =
    let b = fcPtr fc FC_B
    if bdevRead512K (fcH fc) 0 b <> 0 then kptrNull
    elif fatBpbIsFat32K b = 0 || fatBpsOk (kRd16 b 11<bytes>) = 0 then
        putS "[FAT] not a FAT32 volume\n"
        kptrNull
    elif kRd8 b 13<bytes> = 0 ||
         u32ToI64 (kRd32 b 32<bytes>) < int64 (kRd16 b 14<bytes>) + int64 (kRd8 b 16<bytes>) * u32ToI64 (kRd32 b 36<bytes>) ||
         (u32ToI64 (kRd32 b 32<bytes>) - int64 (kRd16 b 14<bytes>) - int64 (kRd8 b 16<bytes>) * u32ToI64 (kRd32 b 36<bytes>)) / int64 (kRd8 b 13<bytes>) >= int64 fatEoc then
        putS "[FAT] invalid geometry\n"
        kptrNull
    else
        let v = pageAllocK ()
        if kIsNull v then kernelPanic "fatMount: no memory"
        kZero v 4096<bytes>
        let k = kRd16 b 11<bytes> / 512
        let spc = kRd8 b 13<bytes> * k
        let rsv = kRd16 b 14<bytes> * k
        let nf = kRd8 b 16<bytes>
        let fsz = u32ToI64 (kRd32 b 36<bytes>) * int64 k
        let tot = u32ToI64 (kRd32 b 32<bytes>) * int64 k
        let data = int64 rsv + int64 nf * fsz
        let nclus = (tot - data) / int64 spc
        fvSet v FV_SPC spc
        fvSet64 v FV_FAT (int64 rsv)
        fvSet v FV_NFATS nf
        fvSet64 v FV_FATSZ fsz
        fvSet64 v FV_DATA data
        fvSet v FV_ROOT (kRd32 b 44<bytes>)
        fvSet v FV_NCLUS (int nclus)
        fvSet v FV_HINT 2
        let fsinfo = kRd16 b 48<bytes>
        fvSet64 v FV_FSINFO (if fsinfo = 0xFFFF then 0L else int64 (fsinfo * k))
        fvSet v FV_CBYTES (spc * 512)
        v

let fatMount (pi: int) (fc: KPtr) =
    let v = fatMountReadOnly fc
    if not (kIsNull v) then
        let writable = partWritable pi
        fvSet v FV_WR writable
        putS "[FAT] part"
        putd pi
        putS " bps="
        putd (kRd16 (fcPtr fc FC_B) 11<bytes>)
        putS " spc512="
        putd (fvGet v FV_SPC)
        putS " fats="
        putd (fvGet v FV_NFATS)
        putS " clusters="
        putd (fvGet v FV_NCLUS)
        putS " root="
        putd (fvGet v FV_ROOT)
        putSel (writable = 1) " rw\n" " ro\n"
        if writable = 1 then fatFsInfoInvalidate v fc
    v

// ---------------------------------------------------------------------------
// Files
// ---------------------------------------------------------------------------

// Create file `name` in dir with len bytes from buffer handle `data` (must
// be padded with zeros to a cluster multiple). Returns 0 or error.
let fatCreate (v: KPtr) (fc: KPtr) (dirClus: int) (name: KPtr) (data: int) (len: int) =
    if fvGet v FV_WR <> 1 then BDEV_EROFS
    else
        let cb = fvGet v FV_CBYTES
        let n = (len + cb - 1) / cb
        fvLock v
        let exists = dirLookup v fc dirClus name
        let first = if exists = 1 || n = 0 then 0 else fatAllocChain v fc n 0
        fvUnlock v
        if exists = 1 then -20
        elif n > 0 && first = 0 then -21
        else
            let h = fcH fc
            let st =
                if n = 0 then 0
                else
                    let w = fatRuns v fc first (int64 len) (fun sec cnt off -> bdevWrite512N64 h sec ((cnt + 511) / 512) data (int off))
                    // Commit the chain and contents before exposing a name.
                    if w = 0 then bdevFlush h else w
            if st <> 0 then st
            else
                fvLock v
                let st2 = if dirFindSlot v fc dirClus = 1 then dirWriteEnt v fc name first len 0x20 else -22
                let commit = if st2 = 0 then bdevFlush h else st2
                fvUnlock v
                commit

// Stream a file through the chunk buffer: g addr bytes -> unit
let fatReadStream (v: KPtr) (fc: KPtr) (clus: int) (size: int64) (g: KPtr -> int -> unit) =
    let h = fcH fc
    let ch = fcPtr fc FC_CHUNK
    let chm = fcGet fc FC_CHUNKM
    fatRuns v fc clus size (fun sec cnt _ ->
        let st = bdevRead512N64 h sec ((cnt + 511) / 512) chm 0
        if st = 0 then g ch cnt
        st)

let fatFileCrc (v: KPtr) (fc: KPtr) (clus: int) (size: int64) =
    let mutable crc = Mem.crc32Init
    let st = fatReadStream v fc clus size (fun a n -> crc <- Mem.crc32Update crc a (n * 1<bytes>))
    if st <> 0 then -1L else u32ToI64 (Mem.crc32Finish crc)

// Test pattern: byte i of a file with seed s
let patByte (seed: int) (i: int) = (i * 31 + seed * 17 + (i >>> 11)) &&& 0xFF

let patFill (buf: KPtr) (seed: int) (len: int) (padTo: int) =
    let mutable i = 0
    while i < len do
        kWr8 buf (i * 1<bytes>) (patByte seed i)
        i <- i + 1
    while i < padTo do
        kWr8 buf (i * 1<bytes>) 0
        i <- i + 1

// 1 if the file's content equals the pattern
let fatVerifyPat (v: KPtr) (fc: KPtr) (clus: int) (size: int) (seed: int) =
    let mutable pos = 0
    let mutable bad = 0
    let st = fatReadStream v fc clus (int64 size) (fun a n ->
        let mutable i = 0
        while i < n && bad = 0 do
            if kRd8 a (i * 1<bytes>) <> patByte seed (pos + i) then bad <- 1
            i <- i + 1
        pos <- pos + n)
    if st = 0 && bad = 0 && pos = size then 1 else 0

// Path lookup "EFI/BOOT/BOOTX64.EFI" given as consecutive 11-byte names
let fatWalk (v: KPtr) (fc: KPtr) (names: KPtr) (count: int) =
    let mutable dir = fvGet v FV_ROOT
    let mutable ok = 1
    let mutable i = 0
    while i < count && ok = 1 do
        if dirLookup v fc dir (kAdd names (i * 11 * 1<bytes>)) = 0 then ok <- 0
        else dir <- fcGet fc FC_FCLUS
        i <- i + 1
    ok

// 8.3 name helpers: write an 11-char literal, set a decimal digit
let nameSet (buf: KPtr) (s: string) = strCopyBytes s buf 11<bytes> |> ignore
let nameDigit (buf: KPtr) (pos: int) (d: int) = kWr8 buf (pos * 1<bytes>) (48 + d)

let fatPutName (e: KPtr) =
    let mutable i = 0
    while i < 11 do
        putc (kRd8 e (i * 1<bytes>))
        i <- i + 1

// Collect root-dir regular files into the list page (32 B each, max 120):
// name(11) | pad | clus @16 | size @24. Returns count.
let dirCollectSec (fc: KPtr) (b: KPtr) =
    let lst = fcPtr fc FC_LIST
    let mutable r = 0
    let mutable o = 0
    while o < 512 && r = 0 do
        let e = kAdd b (o * 1<bytes>)
        let b0 = kRd8 e 0<bytes>
        let attr = kRd8 e 11<bytes>
        let n = int (kRd64 lst 4088<bytes>)
        if b0 = 0 then r <- 1
        elif b0 <> 0xE5 && (attr &&& 0x0F) <> 0x0F && (attr &&& 0x18) = 0 && n < 120 then
            let d = kAdd lst (n * 32 * 1<bytes>)
            kCopy d e 11<bytes>
            kWr64 d 16<bytes> (int64 ((kRd16 e 20<bytes> <<< 16) ||| kRd16 e 26<bytes>))
            kWr64 d 24<bytes> (u32ToI64 (kRd32 e 28<bytes>))
            kWr64 lst 4088<bytes> (int64 (n + 1))
        o <- o + 32
    r

let dirCollect (v: KPtr) (fc: KPtr) (dirClus: int) =
    kWr64 (fcPtr fc FC_LIST) 4088<bytes> 0L
    let _ = dirSectors v fc dirClus (fun _ b -> dirCollectSec fc b)
    int (kRd64 (fcPtr fc FC_LIST) 4088<bytes>)

// Print name/size/crc of every regular file whose name starts with "H"
// (host-written files). Returns number of files with read errors.
let fatReportHostFiles (v: KPtr) (fc: KPtr) (tag: string) =
    fvLock v
    let n = dirCollect v fc (fvGet v FV_ROOT)
    fvUnlock v
    let lst = fcPtr fc FC_LIST
    let mutable errs = 0
    let mutable i = 0
    while i < n do
        let d = kAdd lst (i * 32 * 1<bytes>)
        if kRd8 d 0<bytes> = 72 then
            let crc = fatFileCrc v fc (int (kRd64 d 16<bytes>)) (kRd64 d 24<bytes>)
            if crc < 0L then errs <- errs + 1
            putS tag
            putS " host file "
            fatPutName d
            putS " size="
            putxL (kRd64 d 24<bytes>)
            putS " crc="
            putx32 (int crc)
            nl ()
        i <- i + 1
    errs

// ---------------------------------------------------------------------------
// Boot disk: read \EFI\BOOT\BOOTX64.EFI from an ESP
// ---------------------------------------------------------------------------
let storageCheckEsp (pi: int) =
    let fc = fcOpen pi
    if not (kIsNull fc) then
        let v = fatMount pi fc
        if not (kIsNull v) then
            let names = pageAllocK ()
            nameSet names "EFI        "
            nameSet (kAdd names 11<bytes>) "BOOT       "
            nameSet (kAdd names 22<bytes>) "BOOTX64 EFI"
            if fatWalk v fc names 3 = 1 then
                let clus = fcGet fc FC_FCLUS
                let size = fcGet64 fc FC_FSIZE
                let t0 = nowUs ()
                let crc = fatFileCrc v fc clus size
                let us = nowUs () - t0
                putS "[STOR] ESP part"
                putd pi
                putS " BOOTX64.EFI size="
                putxL size
                putS " crc="
                putx32 (int crc)
                putS " read in "
                putd (int (us / 1000L<us>))
                putS " ms\n"
            else
                putS "[STOR] ESP part"
                putd pi
                putS " has no EFI/BOOT/BOOTX64.EFI\n"
            pageFreeK names

// ---------------------------------------------------------------------------
// Raw block stress on an FSCTEST-RAW partition region
// ---------------------------------------------------------------------------
// Fill block-sized words with (lba, seed) stamps; verify them
let rawStamp (buf: KPtr) (bs: int) (lba: int64) (cnt: int) (seed: int) =
    let mutable b = 0
    while b < cnt do
        let mutable o = 0
        while o < bs do
            kWr64 buf ((b * bs + o) * 1<bytes>) (((lba + int64 b) <<< 20) ||| (int64 seed <<< 8) ||| int64 ((o >>> 3) &&& 0xFF))
            o <- o + 8
        b <- b + 1

let rawCheck (buf: KPtr) (bs: int) (lba: int64) (cnt: int) (seed: int) =
    let mutable bad = 0
    let mutable b = 0
    while b < cnt && bad = 0 do
        let mutable o = 0
        while o < bs && bad = 0 do
            if kRd64 buf ((b * bs + o) * 1<bytes>) <> (((lba + int64 b) <<< 20) ||| (int64 seed <<< 8) ||| int64 ((o >>> 3) &&& 0xFF)) then bad <- 1
            o <- o + 8
        b <- b + 1
    bad

// First write to the raw test partition is held by the q35 recovery harness.
// The regular workload overwrites this LBA and verifies media after recovery.
let rawExpectTimeout (pi: int) =
    let h = bdevOpen pi
    if h = 0 then 1
    else
        let buf = hBounceBuf h
        rawStamp (bufAddrK (bufH buf)) (hBs h) 0L 1 0x123
        putS "[STOR-RECOVERY] issuing probe write\n"
        let st = bdevIo64 h BDEV_WRITE 0L 1 buf 0
        putS "[STOR-RECOVERY] probe status="
        putd st
        nl ()
        if st = BDEV_ETIMEDOUT then 0 else 1

// Worker k of n: own slice of the partition; mixed transfer sizes.
let rawStress (pi: int) (k: int) (n: int) (rounds: int) =
    let h = bdevOpen pi
    let bs = hBs h
    let maxN = fcChunkBytes / bs
    let buf = bdevBufAlloc fcChunkBytes
    let slice = hBlocks64 h / int64 n
    let sbase = slice * int64 k
    let mutable lba = sbase
    let mutable errs = 0
    let mutable ios = 0
    let mutable r = 0
    while r < rounds && errs = 0 do
        let cnt0 = ((r * 7 + k * 3) % maxN) + 1
        let remaining = sbase + slice - lba
        let cnt = if int64 cnt0 > remaining then int remaining else cnt0
        if cnt <= 0 then lba <- sbase
        else
            let a = bufAddrK (bufH buf)
            rawStamp a bs lba cnt (k + r)
            let wst = bdevIo64 h BDEV_WRITE lba cnt buf 0
            if wst <> 0 then
                putS "[STRESS] raw write st="
                putd wst
                nl ()
                errs <- errs + 1
            kZero a (cnt * bs * 1<bytes>)
            if bdevIo64 h BDEV_READ lba cnt buf 0 <> 0 then errs <- errs + 1
            elif rawCheck a bs lba cnt (k + r) <> 0 then
                putS "[STRESS] raw mismatch lba="
                putxL lba
                putS " cnt="
                putd cnt
                putS " got="
                putxL (kRd64 a 0<bytes>)
                putS " rep="
                putx (hReply h)
                nl ()
                errs <- errs + 1
            ios <- ios + 2
            lba <- lba + int64 cnt
        r <- r + 1
    if bdevFlush h <> 0 then errs <- errs + 1
    bdevBufFree buf
    putS "[STRESS] raw worker "
    putd k
    putS " ios="
    putd ios
    putSel (errs = 0) " OK\n" " FAIL\n"
    errs

// The durability profile uses the same block-client contract for native
// partition providers and caches. Only this composer resolves the fixture.
let private durableLink writable =
    match blockLink writable with
    | Some link -> link
    | None -> failwith "durability: no block link"

let private durableSlice backing first blocks =
    match bdevPartitionSlice backing first blocks true with
    | Some scope -> scope
    | None -> failwith "durability: fixture too small or read-only"

let private durableConnect backing lines links =
    let native = durableLink true
    let driver = blockStartNative backing native
    let geo =
        { BlockBytes = bdevPartitionBlockBytes backing; Blocks = bdevPartitionBlocks backing
          Writable = bdevPartitionWritable backing }
    let cache = blockStartCache geo lines links (blockLinkClient native)
    if driver = 0L<procidentity> || cache = 0L<procidentity> then
        for link in links do blockRevoke link
        blockRevoke native
        failwith "durability: block provider or cache spawn failed"
    struct (cache, driver, native)

let private durableStop (links: BlockLink[]) (struct (cache, driver, native)) =
    for link in links do blockCloseClient (blockLinkClient link)
    Proc.waitRetired cache deadlineNever |> ignore
    Proc.waitRetired driver deadlineNever |> ignore
    for link in links do blockRevoke link
    blockRevoke native

let private durableWorker (port, foreign, doneTx, bs, worker) =
    bufCapStrict ()
    let buf = bufAlloc bs
    let mutable result = 0
    if buf <> 0 then
        if worker = 4 then
            // Leave a real data grant queued on a stalled service and exit
            // without receiving. The write must be cancelled, not persisted.
            rawStamp (bufAddrPtr buf) bs 254L 1 0xBAD
            if blockBegin port BDEV_WRITE 254L buf 0<bytes> = 0 then result <- buf
        elif blockBegin foreign BDEV_WRITE 130L buf 0<bytes> = blockDisconnected then
            let first = 8L + int64 worker * 16L
            let mutable i = 0
            let mutable st = 0
            while i < 4 && st = 0 do
                let lba = first + int64 i
                rawStamp (bufAddrPtr buf) bs lba 1 (0x240 + worker)
                st <- blockCall port BDEV_WRITE lba buf 0<bytes>
                i <- i + 1
            if st = 0 then result <- 1
        bufRelease buf
    endpointTrySend doneTx result |> ignore

let private durableStartWorker link foreign bs worker =
    let struct (ctl, tx, rx) = endpointCreate 2
    if ctl = 0L<endpointctl> then failwith "durability: no worker result endpoint"
    let p = spawnWithEndpointWiring "durable-writer" 0 (heapSize 0L<bytes>) 0L<bytes>
                (fun owner ->
                    let doneTx = endpointMoveSend tx owner false
                    match blockMoveClient (blockLinkClient link) owner with
                    | Some port when doneTx <> 0L<sendendpoint> -> Some (port, foreign, doneTx, bs, worker)
                    | _ -> None) durableWorker
    if p = 0L<procidentity> then
        endpointRevoke ctl |> ignore
        failwith "durability: writer spawn failed"
    struct (ctl, rx, p)

let private durableJoin (struct (ctl, rx, p)) =
    let result = sync (endpointRecvEvent rx) 0
    Proc.waitRetired p deadlineNever |> ignore
    endpointRevoke ctl |> ignore
    result

let private storageDurability backing =
    let links = Array.init 7 (fun i -> durableLink (i <> 6))
    let neighbour = [| durableLink true |]
    let main = durableConnect (durableSlice backing 0L 256L) 32 links
    let peer = durableConnect (durableSlice backing 256L 16L) 1 neighbour
    let port = blockLinkClient links.[0]
    let other = blockLinkClient neighbour.[0]
    let ro = blockLinkClient links.[6]
    let bs = int (bdevPartitionBlockBytes backing)
    let buf = bufAlloc bs
    if buf = 0 then failwith "durability: no data buffer"
    let addr = bufAddrPtr buf
    rawStamp addr bs 0L 1 0x621
    if blockCall other BDEV_WRITE 0L buf 0<bytes> <> 0 ||
       blockCall port BDEV_READ 0L buf 0<bytes> <> 0 || kRd64 addr 0<bytes> <> 0L ||
       blockCall other BDEV_READ 0L buf 0<bytes> <> 0 || rawCheck addr bs 0L 1 0x621 <> 0 then
        failwith "durability: cache instance alias"
    if blockCall port BDEV_WRITE 257L buf 0<bytes> <> BDEV_EBOUNDS ||
       blockCall port BDEV_WRITE 130L 0 0<bytes> <> BDEV_EINVAL ||
       blockCall port BDEV_WRITE 130L buf (bufCap buf * 1<bytes>) <> BDEV_EINVAL ||
       blockCall ro BDEV_WRITE 130L buf 0<bytes> <> BDEV_EROFS || bufRefs buf <> 1 then
        failwith "durability: unauthorized write accepted"
    rawStamp addr bs 128L 1 0x123
    if blockCall port BDEV_WRITE 128L buf 0<bytes> <> 0 then failwith "durability: cache write"
    putS "[STOR-DURABILITY] issuing probe flush\n"
    if blockBegin port BDEV_FLUSH 0L 0 0<bytes> <> 0 then failwith "durability: no probe fence"
    // Let the cache take the fence before offering the younger commands.
    // The sole test CPU is also the cache's affinity; there are no other clients yet.
    yield_ ()
    let workers = Array.init 5 (fun i -> durableStartWorker links.[i + 1] port bs i)
    if blockBegin (blockLinkClient links.[1]) BDEV_READ 8L buf 0<bytes> <> blockDisconnected then
        failwith "durability: reused stale client grant"
    let st = blockAwait port
    putS "[STOR-DURABILITY] probe status="
    putd st
    nl ()
    if st <> BDEV_ETIMEDOUT then failwith "durability: expected failed backing fence"
    for i in 0 .. 3 do
        if durableJoin workers.[i] <> 1 then failwith "durability: peer writer failed"
    let abandoned = durableJoin workers.[4]
    putS "[STOR-DURABILITY] bounds, buffer and foreign channel denied\n"
    if blockCall ro BDEV_READ 128L buf 0<bytes> <> 0 || rawCheck addr bs 128L 1 0x123 <> 0 ||
       abandoned <= 0 || bufValid abandoned <> 0 then failwith "durability: lost dirty data or leaked dead client grant"
    putS "[STOR-DURABILITY] dirty read, peer and abandoned grant verified\n"
    putS "[STOR-DURABILITY] issuing final flush\n"
    if blockCall port BDEV_FLUSH 0L 0 0<bytes> <> 0 then failwith "durability: retry fence"
    // The peer has only one line. A miss forces dirty eviction and its own
    // fence; the next miss must recover the same bytes from the backing.
    if blockCall other BDEV_READ 1L buf 0<bytes> <> 0 ||
       blockCall other BDEV_READ 0L buf 0<bytes> <> 0 || rawCheck addr bs 0L 1 0x621 <> 0 then
        failwith "durability: dirty eviction or backing reload failed"
    bufRelease buf
    durableStop links main
    durableStop neighbour peer
    putS "[STOR-DURABILITY] PASS\n"

// ---------------------------------------------------------------------------
// FAT32 stress worker: one big + many small files, verify, read host files
// ---------------------------------------------------------------------------
let fatWorkerBigSize (k: int) = 1048576 + k * 4099
let fatWorkerSmallCount = 24
let fatWorkerSmallSize (k: int) (i: int) = 37 + i * 413 + k * 7
let fatWorkerSeedBig (k: int) = 100 + k
let fatWorkerSeedSmall (k: int) (i: int) = 1000 + k * 100 + i

// name "W<k>BIG   BIN" / "W<k>S<ii>  DAT"
let fatWorkerName (buf: KPtr) (k: int) (i: int) =
    if i < 0 then
        nameSet buf "W0BIG   BIN"
        nameDigit buf 1 k
    else
        nameSet buf "W0S00   DAT"
        nameDigit buf 1 k
        nameDigit buf 3 (i / 10)
        nameDigit buf 4 (i % 10)

let fatWriteOne (v: KPtr) (fc: KPtr) (name: KPtr) (seed: int) (len: int) (bufm: int) =
    let buf = bufAddrK (bufH bufm)
    let cb = fvGet v FV_CBYTES
    let pad = ((len + cb - 1) / cb) * cb
    patFill buf seed len pad
    fatCreate v fc (fvGet v FV_ROOT) name bufm len

let fatCheckOne (v: KPtr) (fc: KPtr) (name: KPtr) (seed: int) (len: int) =
    if dirLookup v fc (fvGet v FV_ROOT) name = 0 then 0
    elif fcGet64 fc FC_FSIZE <> int64 len then 0
    else fatVerifyPat v fc (fcGet fc FC_FCLUS) len seed

let fatWorker (pi: int) (k: int) (v: KPtr) =
    let fc = fcOpen pi
    let name = pageAllocK ()
    let bigLen = fatWorkerBigSize k
    let bigBuf = bdevBufAlloc (bigLen + 65536)
    let mutable errs = 0
    if kIsNull fc || kIsNull name || bigBuf = 0 then errs <- 1
    else
        let buf = bigBuf
        let t0 = nowUs ()
        fatWorkerName name k (-1)
        let st = fatWriteOne v fc name (fatWorkerSeedBig k) bigLen buf
        if st <> 0 then
            putS "[STRESS] big write st="
            putd st
            nl ()
            errs <- errs + 1
        let mutable i = 0
        while i < fatWorkerSmallCount do
            fatWorkerName name k i
            let s = fatWriteOne v fc name (fatWorkerSeedSmall k i) (fatWorkerSmallSize k i) buf
            if s <> 0 then errs <- errs + 1
            i <- i + 1
        let t1 = nowUs ()
        fatWorkerName name k (-1)
        if fatCheckOne v fc name (fatWorkerSeedBig k) bigLen = 0 then errs <- errs + 1
        i <- 0
        while i < fatWorkerSmallCount do
            fatWorkerName name k i
            if fatCheckOne v fc name (fatWorkerSeedSmall k i) (fatWorkerSmallSize k i) = 0 then errs <- errs + 1
            i <- i + 1
        errs <- errs + fatReportHostFiles v fc "[STRESS]"
        putS "[STRESS] fat worker "
        putd k
        putS " cpu"
        putd (getLapicId ())
        putS " wrote "
        putd (fatWorkerSmallCount + 1)
        putS " files in "
        putd (int ((t1 - t0) / 1000L<us>))
        putS " ms, verify "
        putSel (errs = 0) "OK\n" "FAIL\n"
        bdevBufFree bigBuf
    errs

// ---------------------------------------------------------------------------
// JFS + VFS. Test clients and the environment composer never share a stack.
// ---------------------------------------------------------------------------

let vfsCopyIn (m: int) (off: int) (s: string) (n: int) =
    strCopyBytes s (kAdd (msgPayloadK m) (off * 1<bytes>)) (n * 1<bytes>) |> ignore

// create file "nvme.dat" under root, write `chunks` x 1000 pattern bytes, read back
let storageVfsTest (req: int) (resp: int) (chunks: int) =
    let m1 = msgAlloc 32
    msgWriteI32 m1 0 4
    msgWriteI32 m1 4 0
    msgWriteI32 m1 8 1
    msgWriteI32 m1 12 8
    msgWriteI32 m1 16 1
    vfsCopyIn m1 20 "nvme.dat" 8
    let r1 = vfsCall req resp m1
    let ino = if r1 > 0 && msgReadI32 r1 0 = 1 then msgReadI32 r1 4 else 0
    if r1 > 0 then msgRelease r1
    let mutable errs = if ino > 0 then 0 else 1
    let mutable c = 0
    while c < chunks && errs = 0 do
        let m = msgAlloc 1024
        vfsRangeHeader m 3 0 ino (int64 c * 1000L) 1000
        let payload = msgPayloadK m
        let mutable i = 0
        while i < 1000 do
            kWr8 payload ((24 + i) * 1<bytes>) (patByte 7 (c * 1000 + i))
            i <- i + 1
        let r = vfsCall req resp m
        if r <= 0 || msgReadI32 r 4 <> 1000 then errs <- errs + 1
        if r > 0 then msgRelease r
        c <- c + 1
    c <- 0
    while c < chunks && errs = 0 do
        let m = msgAlloc 24
        vfsRangeHeader m 2 0 ino (int64 c * 1000L) 1000
        let r = vfsCall req resp m
        if r <= 0 || msgReadI32 r 0 <> 1 || msgReadI32 r 4 <> 1000 then errs <- errs + 1
        else
            let payload = msgPayloadK r
            let mutable i = 0
            while i < 1000 do
                if kRd8 payload ((8 + i) * 1<bytes>) <> patByte 7 (c * 1000 + i) then errs <- errs + 1
                i <- i + 1
        if r > 0 then msgRelease r
        c <- c + 1
    putS "[STOR] VFS/JFS on test partition: ino="
    putd ino
    putS " wrote+read "
    putd (chunks * 1000)
    putSel (errs = 0) " bytes OK\n" " bytes FAIL\n"
    errs

// Hand the VFS ring pair to the launcher's ring `out` (track E's recorder):
// vReq then vResp once the self-test passed, else 0 0; nothing when out = 0.
let storageVfsOut (out: int) (vReq: int) (vResp: int) =
    if out <> 0 then
        let _ = ringTryWriteWake out vReq
        let _ = ringTryWriteWake out vResp
        ()

// Return the bootstrap connection only after JFS mounted and VFS registered
// its request reader. In particular, this path never writes a test file.
// `pi` is a zero-based partition index and `tag` names the medium in the log.
// Returns (vReq, vResp, jfs pid, vfs pid); both rings are 0 on failure.
let storageOpenJfsAs (tag: string) (pi: int) =
    let fsReq = ringCreate 16
    let fsResp = ringCreate 16
    let vReq = ringCreate 16
    let vResp = ringCreate 16
    let jfsMem = pageAllocK ()
    let vfsMem = pageAllocContiguousK 6
    let mutable jfs = 0<pid>
    let mutable vfs = 0<pid>
    let mutable ready = false
    if fsReq <> 0 && fsResp <> 0 && vReq <> 0 && vResp <> 0 &&
       not (kIsNull jfsMem || kIsNull vfsMem) then
        kZero vfsMem (6 * pageBytes)
        vfs <- Rt.spawnWith "vfs" 0 (Rt.heapSize 0L<bytes>) 0L<bytes> (fsReq, fsResp, vReq, vResp, vfsMem)
                    (fun (fr, fp, vr, vp, m) -> vfsRun fr fp vr vp m)
        if vfs <> 0<pid> then
            jfs <- Rt.spawnWith "jfs" 0 (jfsHeap pi) 0L<bytes> (tag, pi, fsReq, fsResp, jfsMem)
                        (fun (t, p, fr, fp, m) -> jfsProc t p fr fp m)
            if jfs = 0<pid> then ringTryWriteWake fsResp 0 |> ignore
            ready <- sync (Recv vResp) 0 = 1
    if ready then struct (vReq, vResp, int jfs, int vfs)
    else
        if fsReq <> 0 then ringFree fsReq
        if fsResp <> 0 then ringFree fsResp
        if vReq <> 0 then ringFree vReq
        if vResp <> 0 then ringFree vResp
        if not (kIsNull jfsMem) then pageFreeK jfsMem
        if not (kIsNull vfsMem) then pageFreeContiguousK vfsMem 6<pages>
        struct (0, 0, int jfs, int vfs)

let storageOpenJfs (pi: int) =
    let struct (vReq, vResp, _, _) = storageOpenJfsAs "NVME" pi
    struct (vReq, vResp)

let storageStartJfs (pi: int) (out: int) =
    let struct (vReq, vResp) = storageOpenJfs pi
    if vReq = 0 then
        storageVfsOut out 0 0
        1
    else
        let e = storageVfsTest vReq vResp 40
        if e = 0 then storageVfsOut out vReq vResp else storageVfsOut out 0 0
        e

// ---------------------------------------------------------------------------
// Manager process
// ---------------------------------------------------------------------------
let mutable storDoneRing = 0
let mutable storDoneLock = kptrNull

let storSignal (v: int) =
    spinLockK storDoneLock
    let _ = ringTryWriteWake storDoneRing (v + 1)
    spinUnlockK storDoneLock

// Worker k: FAT files (+ raw slice when a raw test partition exists)
let storWorker (fatPi: int) (rawPi: int) (k: int) (n: int) (v: KPtr) =
    let e1 = if not (kIsNull v) then fatWorker fatPi k v else 0
    let e2 = if rawPi >= 0 then rawStress rawPi k n 64 else 0
    storSignal (e1 + e2)

// A whole-disk FAT32 counts as a test volume only if its label is FSCTEST
let storRawFatPi () =
    let r = partFind PART_RAW_FAT 0
    if r >= 0 && partWritable r = 1 then r else -1

let storageRunTests (out: int) =
    let fatPi0 = partFind PART_TEST_FAT 0
    let fatPi = if fatPi0 >= 0 then fatPi0 else storRawFatPi ()
    let rawPi = partFind PART_TEST_RAW 0
    let jfsPi = partFind PART_TEST_JFS 0
    let mutable errs = 0
    if fatPi >= 0 || rawPi >= 0 then
        if rawPi >= 0 && fwcfgFind "opt/fsc/storage_recovery" <> 0 then
            errs <- errs + rawExpectTimeout rawPi
        let fc = if fatPi >= 0 then fcOpen fatPi else kptrNull
        let v = if not (kIsNull fc) then fatMount fatPi fc else kptrNull
        if not (kIsNull v) then errs <- errs + fatReportHostFiles v fc "[STOR]"
        let n = 4
        storDoneRing <- ringCreate 16
        storDoneLock <- pageAllocK ()
        kZero storDoneLock 64<bytes>
        let mutable k = 1
        while k < n do
            let _ = Rt.spawnWith "storage-worker" 0 (heapSize 0L<bytes>) 0L<bytes> (fatPi, rawPi, k, n, v)
                        (fun (fp, rp, worker, count, volume) -> storWorker fp rp worker count volume)
            k <- k + 1
        storWorker fatPi rawPi 0 n v
        let mutable got = 0
        while got < n do
            let r = sync (Recv storDoneRing) 0
            errs <- errs + r - 1
            got <- got + 1
    if jfsPi >= 0 then errs <- errs + storageStartJfs jfsPi out
    else storageVfsOut out 0 0
    if fatPi >= 0 || rawPi >= 0 || jfsPi >= 0 then
        putS "[STOR] self-test "
        putSel (errs = 0) "PASS\n" "FAIL\n"

let storageScanAll () =
    let reply = ringCreate 16
    putS "[STOR] manager: bdevs="
    putd bdevCount
    nl ()
    // NVMe / AHCI disks only: SCSI / USB disks register from their own
    // driver procs and are served by the FS stacks kernel.fs starts on them
    let n0 = bdevCount
    let mutable d = 0
    while d < n0 do
        let kind = bdevKind d
        if kind = BDEV_NVME || kind = BDEV_AHCI || kind = BDEV_SDHCI then
            let n = bdevScanDisk d reply
            if kind = BDEV_SDHCI then sdhciCheck d reply
            putS "[STOR] bdev"
            putd d
            putS " partitions="
            putd n
            nl ()
        d <- d + 1

let storageEspAll () =
    let mutable e = 0
    let mutable pi = partFind PART_ESP 0
    while pi >= 0 do
        storageCheckEsp pi
        e <- e + 1
        pi <- partFind PART_ESP e

// VM-disk lookup check: the test image carries FSCVM-selftest
let storageVmCheck () =
    if partFind PART_VM 0 >= 0 then
        let pi = partFindName "FSCVM-selftest"
        if pi >= 0 && partKind pi = PART_VM && partWritable pi = 1 then
            putS "[STOR] vm-disk FSCVM-selftest found pi="
            putd pi
            nl ()
        else putS "[STOR] vm-disk FSCVM-selftest lookup FAILED\n"

let private storageDmaDisk (kind: int) (controller: int) =
    let mutable found = -1
    let mutable pi = 0
    while pi < partCount do
        let dev = partDev pi
        if partKind pi = PART_TEST_RAW && bdevKind dev = kind && bdevCtrl dev = controller then
            if found >= 0 then kernelPanic "IOMMU: ambiguous FSCTEST-RAW fixture"
            found <- pi
        pi <- pi + 1
    if found < 0 then kernelPanic "IOMMU: missing FSCTEST-RAW fixture"
    found

let private storageDmaIo (pi: int) (seed: int) =
    let h = bdevOpen pi
    let buf = bdevBufAlloc (int pageBytes)
    if h = 0 || buf = 0 then kernelPanic "IOMMU: cannot open block test fixture"
    let bs = hBs h
    let blocks = int pageBytes / bs
    let addr = bufAddrK (bufH buf)
    rawStamp addr bs 0L blocks seed
    if bdevIo64 h BDEV_WRITE 0L blocks buf 0 <> 0 || bdevFlush h <> 0 then
        kernelPanic "IOMMU: translated block write or flush failed"
    kZero addr pageBytes
    if bdevIo64 h BDEV_READ 0L blocks buf 0 <> 0 || rawCheck addr bs 0L blocks seed <> 0 then
        kernelPanic "IOMMU: translated block readback failed"
    bdevBufFree buf
    bdevClose h

let private storageDmaIoTests (triple: bool) =
    storageDmaIo (storageDmaDisk BDEV_NVME 0) 0x33
    storageDmaIo (storageDmaDisk BDEV_AHCI 0) 0x77
    putS "[IOMMU] NVMe and AHCI block write/flush/read verified\n"
    if triple then
        storageDmaIo (storageDmaDisk BDEV_NVME 1) 0xB9
        putS "[IOMMU] Secondary NVMe block write/flush/read verified\n"

// The storage composer delegates only whole readable FAT partitions, in
// lookup order. The firmware process never enumerates the block inventory.
let private storagePublishFirmware (tx: SendEndpoint) =
    let grants = bdevReadGrantsAlloc ()
    let mutable count = 0
    let addKind kind =
        let mutable i = 0
        let mutable pi = partFind kind i
        while pi >= 0 do
            match bdevPartition pi with
            | Some part when bdevReadGrantsPut grants count part -> count <- count + 1
            | _ -> ()
            i <- i + 1
            pi <- partFind kind i
    addKind PART_ESP
    addKind PART_MBR_FAT
    addKind PART_RAW_FAT
    bdevReadGrantsSend grants tx count |> ignore

let mutable private bootLogSinkActive = 0
let mutable private bootLogFlushReq = 0L
let mutable private bootLogFlushAck = 0L

/// Durably flush all buffered kernel logs to RBT-LOG before reboot/poweroff.
let bootLogFlushNow () =
    if bootLogSinkActive <> 0 then
        let req = bootLogFlushReq + 1L
        bootLogFlushReq <- req
        putS "[BOOTLOG] flush before power action\n"
        let dl = deadlineInMs 1500L<ms>
        while bootLogFlushAck < req && not (deadlinePassed dl) do
            syncUntil Never (deadlineInMs 10L<ms>) |> ignore

// Persistent bare-metal boot + Wi-Fi debug log sink on raw GPT partition "RBT-LOG".
// Sector 0 holds selector.efi's breadcrumb ("RBTLOG01\n..."); sectors 1..N hold
// the live kernel log stream flushed incrementally and durably via bdevFlush.
let private bootLogSinkProc (pi: int) =
    bufCapStrict ()
    let h = bdevOpen pi
    if h <> 0 then
        let bs = hBs h
        let totalSecs = hBlocks64 h
        let maxDataSecs = totalSecs - 1L
        if bs = 512 && maxDataSecs >= 16L then
            let chunkBytes = 65536
            let dma = bdevBufAlloc chunkBytes
            if dma <> 0 then
                let maxBytes = min (maxDataSecs * 512L) 4193792L
                let ptr = bufAddrPtr dma
                let mutable flushed = 0L
                let flushRange () =
                    let stop0 = logRingPos
                    let stop = min stop0 maxBytes
                    if stop > flushed && logRingBase <> kptrNull && logRingSize > 0 then
                        let oldest = max 0L (stop0 - int64 logRingSize)
                        let mutable startPos = if flushed < oldest then oldest else flushed
                        // Align down to sector boundary so partial trailing sectors overwrite cleanly.
                        startPos <- (startPos / 512L) * 512L
                        let mutable ok = true
                        while ok && startPos < stop do
                            let take = int (min (int64 chunkBytes) (stop - startPos))
                            let nSecs = (take + 511) / 512
                            let padBytes = nSecs * 512 - take
                            let mutable i = 0
                            while i < take do
                                let ringIdx = int ((startPos + int64 i) &&& int64 (logRingSize - 1))
                                kWr8 ptr (i * 1<bytes>) (kRd8 logRingBase (ringIdx * 1<bytes>))
                                i <- i + 1
                            if padBytes > 0 then
                                kZero (kAdd ptr (take * 1<bytes>)) (padBytes * 1<bytes>)
                            let lba = 1L + (startPos / 512L)
                            if bdevIo64 h BDEV_WRITE lba nSecs dma 0 = 0 then
                                startPos <- startPos + int64 take
                            else ok <- false
                        if ok then
                            bdevFlush h |> ignore
                            flushed <- stop
                bootLogSinkActive <- 1
                putS "[BOOTLOG] active on RBT-LOG pi="
                putd pi
                putS " sectors="
                putd (int totalSecs)
                nl ()
                flushRange ()
                while flushed < maxBytes do
                    let req = bootLogFlushReq
                    if req > bootLogFlushAck then
                        flushRange ()
                        bdevFlush h |> ignore
                        bootLogFlushAck <- req
                    elif logRingPos = flushed then
                        syncUntil (Proc.logChangeEvent flushed) (deadlineInMs 500L<ms>) |> ignore
                    else
                        syncUntil Never (deadlineInMs 250L<ms>) |> ignore
                    flushRange ()
                    let req2 = bootLogFlushReq
                    if req2 > bootLogFlushAck then
                        bdevFlush h |> ignore
                        bootLogFlushAck <- req2
                bootLogSinkActive <- 0
                bdevBufFree dma
        bdevClose h

let private startBootLogSink () =
    let pi = partFind PART_BOOT_LOG 0
    if pi >= 0 && partWritable pi = 1 then
        Rt.spawnWith "bootlog-sink" 0 (heapSize 262144L<bytes>) 32768L<bytes> pi bootLogSinkProc |> ignore

let storageMain (out: int, nvmes: DmaBuf[], ahcis: DmaBuf[], isolation: bool, triple: bool, durable: bool, scan: SendEndpoint, firmware: SendEndpoint) =
    storageScanAll ()
    partPublishScan ()
    startBootLogSink ()
    if firmware <> 0L<sendendpoint> then storagePublishFirmware firmware
    if scan <> 0L<sendendpoint> then
        // The boot composer owns the receive right. Do not publish before
        // it is installed, since endpoints with pending words cannot move.
        let limit = deadlineInMs 10000L<ms>
        if syncUntil (EndpointReceiverInstalled scan) limit > 0 then endpointTrySend scan 1 |> ignore
        endpointCloseSend scan |> ignore
    storageVmCheck ()
    storageEspAll ()
    if isolation then
        storageDmaIoTests triple
        storageVfsOut out 0 0
    elif durable then
        match bdevPartition (partFind PART_TEST_RAW 0) with
        | Some backing -> storageDurability backing
        | None -> failwith "durability: missing native test partition"
        storageVfsOut out 0 0
    elif rootEnvEnabled then storageVfsOut out 0 0
    else storageRunTests out
    putS "[STOR] lost-interrupts="
    let mutable lost = 0
    for c in nvmes do
        if dmaBufValid c then lost <- lost + nvmeLost c
    for h in ahcis do
        if dmaBufValid h then lost <- lost + ahciLost h
    putd lost
    nl ()
    putS "[STOR] DONE\n"

let private storageDmaCanary (buf: KPtr) (start: int<bytes>) =
    let mutable off = start
    while off < pageBytes do
        if kRd32 buf off <> 0xA55AA55A then kernelPanic "IOMMU: cross-domain DMA modified a guard"
        off <- off + 4<bytes>

// Each controlled IDENTIFY fault occurs while both peers remain mapped at
// the same address. Run peer commands before acknowledging the fault and
// repair only the revoked domain, to a new page rather than the old backing.
let private storageDmaIsolation (nvmes: DmaBuf[]) (ahci: DmaBuf) =
    let h = dmaBufK ahci
    let mutable port = 0
    while port < 32 && kIsNull (ahGetPtr h (AH_PORTS + port * 8)) do port <- port + 1
    if port = 32 then kernelPanic "IOMMU: no AHCI test disk"
    let ps = ahGetPtr h (AH_PORTS + port * 8)
    let addr = ioSlot 3071<pages>
    let count = nvmes.Length + 1
    let pages = dmaPages ((2 * count) * 1<pages>)
    let base_ = dmaBufK pages
    let backing = Array.zeroCreate<KPtr> count
    let contexts = Array.zeroCreate<KPtr> count
    let domains = Array.create count ioNoDomain
    let identify i =
        if i = 1 then ahciIoIdentify ps addr
        else nvmeAdmin contexts.[i] 6 0 addr 1 0
    let check i =
        if identify i <> 0 then kernelPanic "IOMMU: live peer IDENTIFY failed"
        if i = 1 then
            if kRd16 backing.[i] 166<bytes> &&& 0x400 = 0 then kernelPanic "IOMMU: missing AHCI IDENTIFY payload"
            storageDmaCanary backing.[i] ahciSectorBytes
        elif kRd16 backing.[i] 0<bytes> <> pciRd16 (nvmeBdf contexts.[i]) 0<regoff> then
            kernelPanic "IOMMU: missing NVMe IDENTIFY payload"
    for i = 0 to count - 1 do
        if i = 1 then domains.[i] <- ahciDmaDomain h
        else
            let c = dmaBufK nvmes.[if i = 0 then 0 else i - 1]
            contexts.[i] <- c
            domains.[i] <- nvmeDmaDomain c
        let buf = kAdd base_ (i * pageBytes)
        backing.[i] <- buf
        kFill32 buf (int pageBytes / 4) 0xA55AA55A
        ioDomainMap domains.[i] addr buf 1<pages> true |> ignore
        ioDomainFlush domains.[i]
    for i = 0 to count - 1 do
        check i
        for j = i + 1 to count - 1 do storageDmaCanary backing.[j] 0<bytes>

    for i = 0 to count - 1 do
        let d = domains.[i]
        let old = backing.[i]
        ioDomainRevoke d addr 1<pages>
        for buf in backing do kFill32 buf (int pageBytes / 4) 0xA55AA55A
        let denied = identify i
        for buf in backing do storageDmaCanary buf 0<bytes>
        for j = 0 to count - 1 do
            if j <> i then
                if ioDomainDenied domains.[j] addr true then kernelPanic "IOMMU: another domain consumed the fault"
                check j
        if (if i = 1 then denied < 0 else denied <> 0 && denied <> 4) || not (ioDomainDenied d addr true) then
            kernelPanic "IOMMU: missing requester-local IDENTIFY fault"
        let fresh = kAdd base_ ((i + count) * pageBytes)
        backing.[i] <- fresh
        kFill32 fresh (int pageBytes / 4) 0xA55AA55A
        ioDomainMap d addr fresh 1<pages> true |> ignore
        ioDomainFlush d
        check i
        storageDmaCanary old 0<bytes>
        if count = 2 then
            if i = 0 then putS "[IOMMU] NVMe peer access blocked; AHCI still translated\n"
            else putS "[IOMMU] AHCI peer access blocked; NVMe still translated\n"
        else
            putS "[IOMMU] fault contained and repaired; both peers progressed phase="
            putd (i + 1)
            nl ()
    for d in domains do ioDomainRevoke d addr 1<pages>
    dmaFree pages

let private storageControllers (subclass: int) (progIf: int) (maxDevices: int) =
    let devices = Array.zeroCreate<Bdf> maxDevices
    let mutable idx = pciFindClass 1 subclass progIf 0
    let mutable n = 0
    while idx >= 0 && n < maxDevices do
        devices.[n] <- pciEntBdf idx
        n <- n + 1
        idx <- pciFindClass 1 subclass progIf (idx + 1)
    devices.[0 .. n - 1]

let private storageProbe (devices: Bdf[]) (domains: IoDomain[]) (offset: int)
                         (test: bool) (fault: bool) (probe: int -> Bdf -> IoDomain -> bool -> bool -> DmaBuf) =
    let owners = Array.zeroCreate<DmaBuf> devices.Length
    let mutable count = 0
    for i = 0 to devices.Length - 1 do
        let owner = probe count devices.[i] domains.[offset + i] test fault
        if dmaBufValid owner then
            owners.[count] <- owner
            count <- count + 1
    owners.[0 .. count - 1]

// The boot composer installs requester domains before starting either driver.
// `out` is the optional VFS ring handoff; it carries no DMA authority.
let storageInitOutWiredAcpi (reserved: bool) (out: int) (scan: SendEndpoint) (firmware: SendEndpoint)
                            (nvmeAcpi: AcpiClient option) (ahciAcpi: AcpiClient option) (sdhciAcpi: AcpiClient option) =
    let ahciProfile = fwcfgFind "opt/fsc/iommu-ahci" <> 0
    let nvmeProfile = fwcfgFind "opt/fsc/iommu" <> 0
    let triple = fwcfgFind "opt/fsc/iommu-triple" <> 0
    let test = fwcfgFind "opt/fsc/iommu-test" <> 0
    let fault = fwcfgFind "opt/fsc/stor_fault" <> 0
    let durable = fwcfgFind "opt/fsc/storage_durability" <> 0
    let amdIr = fwcfgFind "opt/fsc/amdvi-ir" <> 0
    let vtdIr = fwcfgFind "opt/fsc/vtd-ir" <> 0
    let isolation = nvmeProfile && ahciProfile && test
    if (reserved && (nvmeProfile || ahciProfile || triple)) || (triple && not (nvmeProfile && ahciProfile)) then
        kernelPanic "storage: incompatible IOMMU profile"
    if (amdIr && (acpiIvrs = acpiNone || vtdIr)) || (vtdIr && acpiDmar = acpiNone) ||
       ((amdIr || vtdIr) && (not nvmeProfile || ahciProfile)) then
        kernelPanic "storage: invalid interrupt remapping profile"
    let nvmes =
        if reserved || (ahciProfile && not nvmeProfile) then [||]
        else storageControllers 8 2 nvmeMaxCtrl
    let ahcis =
        if reserved || (nvmeProfile && not ahciProfile) then [||]
        else storageControllers 6 1 ahciMaxHba
    if (nvmeProfile && nvmes.Length <> (if triple then 2 else 1)) || (ahciProfile && ahcis.Length <> 1) then
        kernelPanic "storage: IOMMU requester count does not match profile"
    let domains =
        if nvmeProfile || ahciProfile then ioMakeDomains (Array.append nvmes ahcis) (amdIr || vtdIr)
        else Array.create (nvmes.Length + ahcis.Length) ioNoDomain
    let nc = storageProbe nvmes domains 0 test fault nvmeProbe
    let ac = storageProbe ahcis domains nvmes.Length test fault ahciProbe
    let nn = nc.Length
    let na = ac.Length
    if (nvmeProfile && nn <> nvmes.Length) || (ahciProfile && na <> ahcis.Length) then
        kernelPanic "storage: IOMMU requester failed to start"
    if isolation then storageDmaIsolation nc ac.[0]
    if not (reserved || nvmeProfile || ahciProfile) then sdhciInitWithAcpi sdhciAcpi
    else acpiCloseClient sdhciAcpi
    putS "[STOR] nvme="
    putd nn
    putS " ahci="
    putd na
    putS " bdevs="
    putd bdevCount
    nl ()
    if bdevCount > 0 then
        let mutable nvmeClient = nvmeAcpi
        for c in nc do
            nvmeStartDriverWithAcpi c isolation nvmeClient
            nvmeClient <- None
        acpiCloseClient nvmeClient
        let mutable ahciClient = ahciAcpi
        for h in ac do
            ahciStartDriverWithAcpi h ahciClient
            ahciClient <- None
        acpiCloseClient ahciClient
        if isolation then putS "[IOMMU] stale and missing domain grants rejected\n"
        let noPort = 0L<sendendpoint>
        let identity =
            spawnWithEndpointWiring "storage" 0 (Rt.heapSize 1048576L<bytes>) 0L<bytes>
                (fun child ->
                    let ready = if scan = noPort then noPort else endpointMoveSend scan child false
                    let storage = if firmware = noPort then noPort else endpointMoveSend firmware child false
                    if (scan <> noPort && ready = noPort) || (firmware <> noPort && storage = noPort) then None
                    else Some (out, nc, ac, isolation, triple, durable, ready, storage)) storageMain
        putS "[STOR] manager pid="
        putd (int (procIdentityPid identity))
        nl ()
        if identity = 0L<procidentity> then
            endpointCloseSend firmware |> ignore
            0
        else 1
    else
        acpiCloseClient nvmeAcpi
        acpiCloseClient ahciAcpi
        endpointCloseSend firmware |> ignore
        storageVfsOut out 0 0
        0

let storageInitOutWired (reserved: bool) (out: int) (scan: SendEndpoint) (firmware: SendEndpoint) =
    storageInitOutWiredAcpi reserved out scan firmware None None None

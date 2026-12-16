[<AutoOpen>]
module Storage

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
let fcChunkBytes = 131072

let fcGet (fc: int) (off: int) = ptrRead64 (fc + off)
let fcSet (fc: int) (off: int) (v: int) = ptrWrite64 (fc + off) v

let fcOpen (pi: int) =
    let fc = pageAlloc ()
    if fc = 0 then 0
    else
        memzero fc 4096
        let h = bdevOpen pi
        let a = bdevBufAlloc 512
        let b = bdevBufAlloc 512
        let c = bdevBufAlloc 512
        let ch = bdevBufAlloc fcChunkBytes
        let lst = pageAlloc ()
        if h = 0 || a = 0 || b = 0 || c = 0 || ch = 0 || lst = 0 then 0
        else
            fcSet fc FC_H h
            fcSet fc FC_A (bdevBufAddr a)
            fcSet fc FC_B (bdevBufAddr b)
            fcSet fc FC_C (bdevBufAddr c)
            fcSet fc FC_CHUNK (bdevBufAddr ch)
            fcSet fc FC_CHUNKM ch
            fcSet fc FC_CSEC -1
            fcSet fc FC_LIST lst
            fc

let fcH (fc: int) = fcGet fc FC_H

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
let FV_PART = 88
let FV_CBYTES = 96

let fvGet (v: int) (off: int) = ptrRead64 (v + off)
let fvSet (v: int) (off: int) (x: int) = ptrWrite64 (v + off) x

let fvLock (v: int) =
    while cpuXchg64 (v + FV_LOCK) 1 <> 0 do
        yield_ ()

let fvUnlock (v: int) =
    cpuMfence ()
    ptrWrite64 (v + FV_LOCK) 0

let fatEoc = 0x0FFFFFF8
let fatMask = 0x0FFFFFFF

let clusSec (v: int) (cl: int) = fvGet v FV_DATA + (cl - 2) * fvGet v FV_SPC

// FAT sector I/O
let fatReadSec (v: int) (fc: int) (sec: int) (buf: int) =
    bdevRead512 (fcH fc) (fvGet v FV_FAT + sec) buf

let fatWriteSec (v: int) (fc: int) (sec: int) (buf: int) =
    let mutable st = 0
    let mutable k = 0
    while k < fvGet v FV_NFATS && st = 0 do
        st <- bdevWrite512 (fcH fc) (fvGet v FV_FAT + k * fvGet v FV_FATSZ + sec) buf
        k <- k + 1
    st

// FAT entry via the per-process cache (chains of finished files only)
let fatGet (v: int) (fc: int) (cl: int) =
    let sec = cl / 128
    let a = fcGet fc FC_A
    let ok =
        if fcGet fc FC_CSEC = sec then 0
        else
            let st = fatReadSec v fc sec a
            fcSet fc FC_CSEC (if st = 0 then sec else -1)
            st
    if ok <> 0 then fatEoc
    else (ptrRead32 (a + (cl - sec * 128) * 4)) &&& fatMask

// Read-modify-write one FAT entry (uncached; caller holds the lock)
let fatSetEntry (v: int) (fc: int) (cl: int) (value: int) =
    let sec = cl / 128
    let c = fcGet fc FC_C
    let st = fatReadSec v fc sec c
    if st <> 0 then st
    else
        let e = c + (cl - sec * 128) * 4
        ptrWrite32 e (((ptrRead32 e) &&& (0xF <<< 28)) ||| (value &&& fatMask))
        fatWriteSec v fc sec c

// Allocate a chain of n clusters linked after `prev` (0 = new chain).
// Caller holds the lock. Returns first cluster or 0.
let fatAllocChain (v: int) (fc: int) (n: int) (prev0: int) =
    let a = fcGet fc FC_A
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
                    let e = a + i * 4
                    if cl >= 2 && cl < ncl && ((ptrRead32 e) &&& fatMask) = 0 then
                        ptrWrite32 e (((ptrRead32 e) &&& (0xF <<< 28)) ||| fatMask)
                        if prev <> 0 then
                            if prev / 128 = sec then
                                let pe = a + (prev - sec * 128) * 4
                                ptrWrite32 pe (((ptrRead32 pe) &&& (0xF <<< 28)) ||| cl)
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
let fatRuns (v: int) (fc: int) (clus: int) (bytes: int) (f: int -> int -> int -> int) =
    let cb = fvGet v FV_CBYTES
    let mutable cur = clus
    let mutable left = bytes
    let mutable off = 0
    let mutable st = 0
    while left > 0 && st = 0 do
        if cur < 2 || cur >= fatEoc then
            putS "[FAT] chain ends early: first="
            putd clus
            putS " at="
            putd cur
            putS " left="
            putd left
            putS " of "
            putd bytes
            nl ()
            st <- -10
        else
            let start = cur
            let mutable run = 1
            let mutable next = fatGet v fc cur
            while next = cur + 1 && (run + 1) * cb <= fcChunkBytes && run * cb < left do
                cur <- next
                run <- run + 1
                next <- fatGet v fc cur
            let n = if run * cb < left then run * cb else left
            st <- f (clusSec v start) n off
            left <- left - n
            off <- off + n
            cur <- next
            yield_ ()
    st

// ---------------------------------------------------------------------------
// Directories (root or any directory cluster); 8.3 names, 11 bytes
// ---------------------------------------------------------------------------
let fatNameEq (e: int) (name: int) =
    let mutable ok = 1
    let mutable i = 0
    while i < 11 && ok = 1 do
        if ptrRead8 (e + i) <> ptrRead8 (name + i) then ok <- 0
        i <- i + 1
    ok

// Visit every directory sector: f sectorLba buf -> 0 continue, 1 stop.
// Returns 1 if stopped by f, 0 at end of directory, <0 on error.
let dirSectors (v: int) (fc: int) (dirClus: int) (f: int -> int -> int) =
    let b = fcGet fc FC_B
    let spc = fvGet v FV_SPC
    let mutable cl = dirClus
    let mutable r = 0
    let mutable fin = 0
    while fin = 0 do
        if cl < 2 || cl >= fatEoc then fin <- 1
        else
            let mutable s = 0
            while s < spc && fin = 0 do
                let lba = clusSec v cl + s
                if bdevRead512 (fcH fc) lba b <> 0 then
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
let dirScanSec (fc: int) (b: int) (name: int) =
    let mutable r = 0
    let mutable o = 0
    while o < 512 && r = 0 do
        let e = b + o
        let b0 = ptrRead8 e
        if b0 = 0 then r <- 2
        elif b0 <> 0xE5 && (ptrRead8 (e + 11) &&& 0x08) = 0 && fatNameEq e name = 1 then
            fcSet fc FC_FCLUS (((ptrRead16 (e + 20)) <<< 16) ||| ptrRead16 (e + 26))
            fcSet fc FC_FSIZE (ptrRead32 (e + 28))
            fcSet fc FC_FATTR (ptrRead8 (e + 11))
            r <- 1
        o <- o + 32
    r

let dirLookup (v: int) (fc: int) (dirClus: int) (name: int) =
    let r = dirSectors v fc dirClus (fun _ b -> dirScanSec fc b name)
    if r = 1 then 1 else 0

// Free slot search: sets FC_SLOTSEC/OFF; returns 1 if found
let dirSlotSec (fc: int) (lba: int) (b: int) =
    let mutable r = 0
    let mutable o = 0
    while o < 512 && r = 0 do
        let b0 = ptrRead8 (b + o)
        if b0 = 0 || b0 = 0xE5 then
            fcSet fc FC_SLOTSEC lba
            fcSet fc FC_SLOTOFF o
            r <- 1
        o <- o + 32
    r

// Last cluster of a chain
let fatLast (v: int) (fc: int) (cl0: int) =
    let mutable cl = cl0
    let mutable next = fatGet v fc cl
    while next >= 2 && next < fatEoc do
        cl <- next
        next <- fatGet v fc cl
    cl

// Zero all sectors of a cluster (used for new directory clusters)
let fatZeroClus (v: int) (fc: int) (cl: int) =
    let ch = fcGet fc FC_CHUNK
    let cb = fvGet v FV_CBYTES
    memzero ch cb
    bdevWrite512N (fcH fc) (clusSec v cl) (cb / 512) (fcGet fc FC_CHUNKM) 0

// Find (or make, by extending the directory) a free entry slot. Lock held.
let dirFindSlot (v: int) (fc: int) (dirClus: int) =
    let r = dirSectors v fc dirClus (fun lba b -> dirSlotSec fc lba b)
    if r = 1 then 1
    else
        fcSet fc FC_CSEC -1
        let last = fatLast v fc dirClus
        let nc = fatAllocChain v fc 1 last
        if nc = 0 then 0
        elif fatZeroClus v fc nc <> 0 then 0
        else
            fcSet fc FC_SLOTSEC (clusSec v nc)
            fcSet fc FC_SLOTOFF 0
            1

// Fixed timestamp 2026-12-14 12:00:00
let fatDate = ((2026 - 1980) <<< 9) ||| (12 <<< 5) ||| 14
let fatTime = 12 <<< 11

let dirWriteEnt (v: int) (fc: int) (name: int) (clus: int) (size: int) (attr: int) =
    let b = fcGet fc FC_B
    let lba = fcGet fc FC_SLOTSEC
    let st = bdevRead512 (fcH fc) lba b
    if st <> 0 then st
    else
        let e = b + fcGet fc FC_SLOTOFF
        memzero e 32
        bdevCopy e name 11
        ptrWrite8 (e + 11) attr
        ptrWrite16 (e + 14) fatTime
        ptrWrite16 (e + 16) fatDate
        ptrWrite16 (e + 18) fatDate
        ptrWrite16 (e + 20) ((clus >>> 16) &&& 0xFFFF)
        ptrWrite16 (e + 22) fatTime
        ptrWrite16 (e + 24) fatDate
        ptrWrite16 (e + 26) (clus &&& 0xFFFF)
        ptrWrite32 (e + 28) size
        bdevWrite512 (fcH fc) lba b

// ---------------------------------------------------------------------------
// Mount
// ---------------------------------------------------------------------------
// FSInfo: invalidate free count / next-free hint (we don't track them)
let fatFsInfoInvalidate (v: int) (fc: int) =
    let s = fvGet v FV_FSINFO
    if s > 0 && s < 0xFFFF then
        let b = fcGet fc FC_B
        if bdevRead512 (fcH fc) s b = 0 then
            let sig1 = (0x4161 <<< 16) ||| 0x5252   // "RRaA"
            if ptrRead32 b = sig1 then
                ptrWrite32 (b + 488) u32Mask
                ptrWrite32 (b + 492) u32Mask
                let _ = bdevWrite512 (fcH fc) s b
                ()

// Mount the FAT32 on partition pi using fc's handle. Returns volume page or 0.
let fatBpsOk (bps: int) = if bps = 512 || bps = 1024 || bps = 2048 || bps = 4096 then 1 else 0

// All volume geometry is kept in 512-byte units (k = bytesPerSector / 512),
// so 4Kn volumes work through the same 512-byte sector view.
let fatMount (pi: int) (fc: int) =
    let b = fcGet fc FC_B
    if bdevRead512 (fcH fc) 0 b <> 0 then 0
    elif fatBpbIsFat32 b = 0 || fatBpsOk (ptrRead16 (b + 11)) = 0 then
        putS "[FAT] not a FAT32 volume\n"
        0
    else
        let v = pageAlloc ()
        memzero v 4096
        let k = ptrRead16 (b + 11) / 512
        let spc = ptrRead8 (b + 13) * k
        let rsv = ptrRead16 (b + 14) * k
        let nf = ptrRead8 (b + 16)
        let fsz = ptrRead32 (b + 36) * k
        let tot = ptrRead32 (b + 32) * k
        fvSet v FV_SPC spc
        fvSet v FV_FAT rsv
        fvSet v FV_NFATS nf
        fvSet v FV_FATSZ fsz
        fvSet v FV_DATA (rsv + nf * fsz)
        fvSet v FV_ROOT (ptrRead32 (b + 44))
        fvSet v FV_NCLUS ((tot - (rsv + nf * fsz)) / spc)
        fvSet v FV_HINT 2
        fvSet v FV_FSINFO (ptrRead16 (b + 48) * k)
        fvSet v FV_WR (partWritable pi)
        fvSet v FV_PART pi
        fvSet v FV_CBYTES (spc * 512)
        putS "[FAT] part"
        putd pi
        putS " bps="
        putd (k * 512)
        putS " spc512="
        putd spc
        putS " fats="
        putd nf
        putS " clusters="
        putd (fvGet v FV_NCLUS)
        putS " root="
        putd (fvGet v FV_ROOT)
        putSel (partWritable pi = 1) " rw\n" " ro\n"
        if partWritable pi = 1 then fatFsInfoInvalidate v fc
        v

// ---------------------------------------------------------------------------
// Files
// ---------------------------------------------------------------------------

// Create file `name` in dir with len bytes from buffer handle `data` (must
// be padded with zeros to a cluster multiple). Returns 0 or error.
let fatCreate (v: int) (fc: int) (dirClus: int) (name: int) (data: int) (len: int) =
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
                else fatRuns v fc first len (fun sec cnt off -> bdevWrite512N h sec ((cnt + 511) / 512) data off)
            if st <> 0 then st
            else
                fvLock v
                let st2 = if dirFindSlot v fc dirClus = 1 then dirWriteEnt v fc name first len 0x20 else -22
                fvUnlock v
                st2

// Stream a file through the chunk buffer: g addr bytes -> unit
let fatReadStream (v: int) (fc: int) (clus: int) (size: int) (g: int -> int -> unit) =
    let h = fcH fc
    let ch = fcGet fc FC_CHUNK
    let chm = fcGet fc FC_CHUNKM
    fatRuns v fc clus size (fun sec cnt _ ->
        let st = bdevRead512N h sec ((cnt + 511) / 512) chm 0
        if st = 0 then g ch cnt
        st)

let fatFileCrc (v: int) (fc: int) (clus: int) (size: int) =
    let mutable crc = u32Mask
    let st = fatReadStream v fc clus size (fun a n -> crc <- crc32Update crc a n)
    if st <> 0 then -1 else crc ^^^ u32Mask

// Test pattern: byte i of a file with seed s
let patByte (seed: int) (i: int) = (i * 31 + seed * 17 + (i >>> 11)) &&& 0xFF

let patFill (buf: int) (seed: int) (len: int) (padTo: int) =
    let mutable i = 0
    while i < len do
        ptrWrite8 (buf + i) (patByte seed i)
        i <- i + 1
    while i < padTo do
        ptrWrite8 (buf + i) 0
        i <- i + 1

// 1 if the file's content equals the pattern
let fatVerifyPat (v: int) (fc: int) (clus: int) (size: int) (seed: int) =
    let mutable pos = 0
    let mutable bad = 0
    let st = fatReadStream v fc clus size (fun a n ->
        let mutable i = 0
        while i < n && bad = 0 do
            if ptrRead8 (a + i) <> patByte seed (pos + i) then bad <- 1
            i <- i + 1
        pos <- pos + n)
    if st = 0 && bad = 0 && pos = size then 1 else 0

// Path lookup "EFI/BOOT/BOOTX64.EFI" given as consecutive 11-byte names
let fatWalk (v: int) (fc: int) (names: int) (count: int) =
    let mutable dir = fvGet v FV_ROOT
    let mutable ok = 1
    let mutable i = 0
    while i < count && ok = 1 do
        if dirLookup v fc dir (names + i * 11) = 0 then ok <- 0
        else dir <- fcGet fc FC_FCLUS
        i <- i + 1
    ok

// 8.3 name helpers: write an 11-char literal, set a decimal digit
let nameSet (buf: int) (s: string) = strCopyBytes s (kptrOf (int64 buf)) 11<bytes> |> ignore
let nameDigit (buf: int) (pos: int) (d: int) = ptrWrite8 (buf + pos) (48 + d)

let fatPutName (e: int) =
    let mutable i = 0
    while i < 11 do
        putc (ptrRead8 (e + i))
        i <- i + 1

// Collect root-dir regular files into the list page (32 B each, max 120):
// name(11) | pad | clus @16 | size @24. Returns count.
let dirCollectSec (fc: int) (b: int) =
    let lst = fcGet fc FC_LIST
    let mutable r = 0
    let mutable o = 0
    while o < 512 && r = 0 do
        let e = b + o
        let b0 = ptrRead8 e
        let attr = ptrRead8 (e + 11)
        let n = ptrRead64 (lst + 4088)
        if b0 = 0 then r <- 1
        elif b0 <> 0xE5 && (attr &&& 0x0F) <> 0x0F && (attr &&& 0x18) = 0 && n < 120 then
            let d = lst + n * 32
            bdevCopy d e 11
            ptrWrite64 (d + 16) (((ptrRead16 (e + 20)) <<< 16) ||| ptrRead16 (e + 26))
            ptrWrite64 (d + 24) (ptrRead32 (e + 28))
            ptrWrite64 (lst + 4088) (n + 1)
        o <- o + 32
    r

let dirCollect (v: int) (fc: int) (dirClus: int) =
    ptrWrite64 (fcGet fc FC_LIST + 4088) 0
    let _ = dirSectors v fc dirClus (fun _ b -> dirCollectSec fc b)
    ptrRead64 (fcGet fc FC_LIST + 4088)

// Print name/size/crc of every regular file whose name starts with "H"
// (host-written files). Returns number of files with read errors.
let fatReportHostFiles (v: int) (fc: int) (tag: string) =
    fvLock v
    let n = dirCollect v fc (fvGet v FV_ROOT)
    fvUnlock v
    let lst = fcGet fc FC_LIST
    let mutable errs = 0
    let mutable i = 0
    while i < n do
        let d = lst + i * 32
        if ptrRead8 d = 72 then
            let crc = fatFileCrc v fc (ptrRead64 (d + 16)) (ptrRead64 (d + 24))
            if crc < 0 then errs <- errs + 1
            putS tag
            putS " host file "
            fatPutName d
            putS " size="
            putd (ptrRead64 (d + 24))
            putS " crc="
            putx32 crc
            nl ()
        i <- i + 1
    errs

// ---------------------------------------------------------------------------
// Boot disk: read \EFI\BOOT\BOOTX64.EFI from an ESP
// ---------------------------------------------------------------------------
let storageCheckEsp (pi: int) =
    let fc = fcOpen pi
    if fc <> 0 then
        let v = fatMount pi fc
        if v <> 0 then
            let names = pageAlloc ()
            nameSet names "EFI        "
            nameSet (names + 11) "BOOT       "
            nameSet (names + 22) "BOOTX64 EFI"
            if fatWalk v fc names 3 = 1 then
                let clus = fcGet fc FC_FCLUS
                let size = fcGet fc FC_FSIZE
                let t0 = cpuRdtsc ()
                let crc = fatFileCrc v fc clus size
                let us = (cpuRdtsc () - t0) / bdevTscPerUs ()
                putS "[STOR] ESP part"
                putd pi
                putS " BOOTX64.EFI size="
                putd size
                putS " crc="
                putx32 crc
                putS " read in "
                putd (us / 1000)
                putS " ms\n"
            else
                putS "[STOR] ESP part"
                putd pi
                putS " has no EFI/BOOT/BOOTX64.EFI\n"
            pageFree names

// ---------------------------------------------------------------------------
// Raw block stress on an FSCTEST-RAW partition region
// ---------------------------------------------------------------------------
// Fill block-sized words with (lba, seed) stamps; verify them
let rawStamp (buf: int) (bs: int) (lba: int) (cnt: int) (seed: int) =
    let mutable b = 0
    while b < cnt do
        let mutable o = 0
        while o < bs do
            ptrWrite64 (buf + b * bs + o) (((lba + b) <<< 20) ||| (seed <<< 8) ||| ((o >>> 3) &&& 0xFF))
            o <- o + 8
        b <- b + 1

let rawCheck (buf: int) (bs: int) (lba: int) (cnt: int) (seed: int) =
    let mutable bad = 0
    let mutable b = 0
    while b < cnt && bad = 0 do
        let mutable o = 0
        while o < bs && bad = 0 do
            if ptrRead64 (buf + b * bs + o) <> (((lba + b) <<< 20) ||| (seed <<< 8) ||| ((o >>> 3) &&& 0xFF)) then bad <- 1
            o <- o + 8
        b <- b + 1
    bad

// Worker k of n: own slice of the partition; mixed transfer sizes.
let rawStress (pi: int) (k: int) (n: int) (rounds: int) =
    let h = bdevOpen pi
    let bs = hBs h
    let maxN = fcChunkBytes / bs
    let buf = bdevBufAlloc fcChunkBytes
    let slice = hBlocks h / n
    let sbase = slice * k
    let mutable lba = sbase
    let mutable errs = 0
    let mutable ios = 0
    let mutable r = 0
    while r < rounds && errs = 0 do
        let cnt0 = ((r * 7 + k * 3) % maxN) + 1
        let cnt = if lba + cnt0 > sbase + slice then sbase + slice - lba else cnt0
        if cnt <= 0 then lba <- sbase
        else
            let a = bdevBufAddr buf
            rawStamp a bs lba cnt (k + r)
            let wst = bdevIo h BDEV_WRITE lba cnt buf 0
            if wst <> 0 then
                putS "[STRESS] raw write st="
                putd wst
                nl ()
                errs <- errs + 1
            memzero a (cnt * bs)
            if bdevIo h BDEV_READ lba cnt buf 0 <> 0 then errs <- errs + 1
            elif rawCheck a bs lba cnt (k + r) <> 0 then
                putS "[STRESS] raw mismatch lba="
                putd lba
                putS " cnt="
                putd cnt
                putS " got="
                putx (ptrRead64 a)
                putS " a="
                putx a
                putS " rep="
                putx (ptrRead64 (h + 32))
                nl ()
                errs <- errs + 1
            ios <- ios + 2
            lba <- lba + cnt
        r <- r + 1
    let _ = bdevFlush h
    bdevBufFree buf
    putS "[STRESS] raw worker "
    putd k
    putS " ios="
    putd ios
    putSel (errs = 0) " OK\n" " FAIL\n"
    errs

// ---------------------------------------------------------------------------
// FAT32 stress worker: one big + many small files, verify, read host files
// ---------------------------------------------------------------------------
let fatWorkerBigSize (k: int) = 1048576 + k * 4099
let fatWorkerSmallCount = 24
let fatWorkerSmallSize (k: int) (i: int) = 37 + i * 413 + k * 7
let fatWorkerSeedBig (k: int) = 100 + k
let fatWorkerSeedSmall (k: int) (i: int) = 1000 + k * 100 + i

// name "W<k>BIG   BIN" / "W<k>S<ii>  DAT"
let fatWorkerName (buf: int) (k: int) (i: int) =
    if i < 0 then
        nameSet buf "W0BIG   BIN"
        nameDigit buf 1 k
    else
        nameSet buf "W0S00   DAT"
        nameDigit buf 1 k
        nameDigit buf 3 (i / 10)
        nameDigit buf 4 (i % 10)

let fatWriteOne (v: int) (fc: int) (name: int) (seed: int) (len: int) (bufm: int) =
    let buf = bdevBufAddr bufm
    let cb = fvGet v FV_CBYTES
    let pad = ((len + cb - 1) / cb) * cb
    patFill buf seed len pad
    fatCreate v fc (fvGet v FV_ROOT) name bufm len

let fatCheckOne (v: int) (fc: int) (name: int) (seed: int) (len: int) =
    if dirLookup v fc (fvGet v FV_ROOT) name = 0 then 0
    elif fcGet fc FC_FSIZE <> len then 0
    else fatVerifyPat v fc (fcGet fc FC_FCLUS) len seed

let fatWorker (pi: int) (k: int) (v: int) =
    let fc = fcOpen pi
    let name = pageAlloc ()
    let bigLen = fatWorkerBigSize k
    let bigBuf = bdevBufAlloc (bigLen + 65536)
    let mutable errs = 0
    if fc = 0 || name = 0 || bigBuf = 0 then errs <- 1
    else
        let buf = bigBuf
        let t0 = cpuRdtsc ()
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
        let _ = bdevFlush (fcH fc)
        let t1 = cpuRdtsc ()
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
        putd ((t1 - t0) / bdevTscPerUs () / 1000)
        putS " ms, verify "
        putSel (errs = 0) "OK\n" "FAIL\n"
        bdevBufFree bigBuf
    errs

// ---------------------------------------------------------------------------
// JFS + VFS on an FSCTEST-JFS partition (existing jfsProc/vfsProc unchanged)
// ---------------------------------------------------------------------------
let vfsCall (req: int) (resp: int) (m: int) =
    let _ = ringTryWriteWake req m
    sync (Recv resp) 0

let vfsCopyIn (m: int) (off: int) (s: string) (n: int) =
    strCopyBytes s (kptrOf (int64 (msgPayload m + off))) (n * 1<bytes>) |> ignore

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
        let m = msgAlloc 1020
        msgWriteI32 m 0 3
        msgWriteI32 m 4 0
        msgWriteI32 m 8 ino
        msgWriteI32 m 12 (c * 1000)
        msgWriteI32 m 16 1000
        let mutable i = 0
        while i < 1000 do
            ptrWrite8 (msgPayload m + 20 + i) (patByte 7 (c * 1000 + i))
            i <- i + 1
        let r = vfsCall req resp m
        if r <= 0 || msgReadI32 r 4 <> 1000 then errs <- errs + 1
        if r > 0 then msgRelease r
        c <- c + 1
    c <- 0
    while c < chunks && errs = 0 do
        let m = msgAlloc 20
        msgWriteI32 m 0 2
        msgWriteI32 m 4 0
        msgWriteI32 m 8 ino
        msgWriteI32 m 12 (c * 1000)
        msgWriteI32 m 16 1000
        let r = vfsCall req resp m
        if r <= 0 || msgReadI32 r 0 <> 1 || msgReadI32 r 4 <> 1000 then errs <- errs + 1
        else
            let mutable i = 0
            while i < 1000 do
                if ptrRead8 (msgPayload r + 8 + i) <> patByte 7 (c * 1000 + i) then errs <- errs + 1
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

let storageStartJfs (pi: int) (out: int) =
    // jfsProc opens its own handle on partition pi (sent as pi + 1)
    let partR = ringCreate 4
    let _ = ringTryWrite partR (pi + 1)
    let fsReq = ringCreate 16
    let fsResp = ringCreate 16
    let jfsMem = pageAllocContiguous 19
    memzero jfsMem (19 * 4096)
    ptrWrite64 (jfsMem + 18 * 4096) fsReq
    ptrWrite64 (jfsMem + 18 * 4096 + 8) fsResp
    let vReq = ringCreate 16
    let vResp = ringCreate 16
    let vfsMem = pageAllocContiguous 6
    memzero vfsMem (6 * 4096)
    let p2 = spawn (fun () -> jfsProc "NVME" partR jfsMem)
    let p3 = spawn (fun () -> vfsProc fsReq fsResp vReq vResp vfsMem)
    putS "[STOR] JFS stack pids "
    putd p2
    putc 32
    putd p3
    nl ()
    if p2 < 0 || p3 < 0 then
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
let mutable storDoneLock = 0

let storSignal (v: int) =
    spinLock storDoneLock
    let _ = ringTryWriteWake storDoneRing (v + 1)
    spinUnlock storDoneLock

// Worker k: FAT files (+ raw slice when a raw test partition exists)
let storWorker (fatPi: int) (rawPi: int) (k: int) (n: int) (v: int) =
    let e1 = if v <> 0 then fatWorker fatPi k v else 0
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
        let fc = if fatPi >= 0 then fcOpen fatPi else 0
        let v = if fc <> 0 then fatMount fatPi fc else 0
        if v <> 0 then errs <- errs + fatReportHostFiles v fc "[STOR]"
        let n = 4
        storDoneRing <- ringCreate 16
        storDoneLock <- pageAlloc ()
        memzero storDoneLock 64
        let mutable k = 1
        while k < n do
            let kk = k
            let _ = spawn (fun () -> storWorker fatPi rawPi kk n v)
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
        if bdevKind d = BDEV_NVME || bdevKind d = BDEV_AHCI then
            let n = bdevScanDisk d reply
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

let storageMain (out: int) =
    storageScanAll ()
    cpuMfence ()
    partScanDone <- 1
    storageVmCheck ()
    storageEspAll ()
    storageRunTests out
    putS "[STOR] lost-interrupts="
    putd (nvmeLostTotal () + ahciLostTotal ())
    nl ()
    putS "[STOR] DONE\n"

// Kernel entry: probe, start drivers, start the manager. 1 if any disk.
// out: 0, or a ring that gets the VFS ring pair of the test JFS stack
// (storageVfsOut; track E's recorder).
let storageInitOut (out: int) =
    let nn = nvmeProbeAll ()
    let na = ahciProbeAll ()
    putS "[STOR] nvme="
    putd nn
    putS " ahci="
    putd na
    putS " bdevs="
    putd bdevCount
    nl ()
    if bdevCount > 0 then
        let _ = nvmeStartDrivers ()
        let _ = ahciStartDrivers ()
        let pid = spawn (fun () ->
            storageMain out)
        putS "[STOR] manager pid="
        putd pid
        nl ()
        1
    else
        storageVfsOut out 0 0
        0

let storageInit () = storageInitOut 0

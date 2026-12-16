[<AutoOpen>]
module Fat32

// ============================================================================
// FAT32 helpers — closure-based, device-agnostic via rd/wr functions
// ============================================================================

// Read a single FAT cluster chain entry
let fatReadEntry (rd: int -> int) (fatStart: int) (cluster: int) =
    let off = cluster * 4
    let fm = rd (fatStart + off / 512)
    if fm <= 0 then -1
    else
        let v = ptrRead32 (msgPayload fm + off % 512) &&& 0x0FFFFFFF
        msgRelease fm
        v

// Compare 11-byte 8.3 names
let name83match (entryAddr: int) (nameAddr: int) : int =
    let rec cmp i =
        if i >= 11 then 1
        else if ptrRead8 (entryAddr + i) <> ptrRead8 (nameAddr + i) then 0
        else cmp (i + 1)
    cmp 0

// Fold a function over every valid directory entry in a cluster chain.
// f receives (acc, entryPtr) — entryPtr is borrowed (valid only during the call).
let dirFold (rd: int -> int) (fatStart: int) (dataStart: int) (spc: int) (dirCluster: int) (init: int) (f: int -> int -> int) =
    let mutable clus = dirCluster
    let mutable acc = init
    let mutable stop = 0
    while clus >= 2 && clus < 0x0FFFFFF8 && stop = 0 do
        let sm = rd (dataStart + (clus - 2) * spc)
        if sm <= 0 then stop <- 1
        else
            let buf = msgPayload sm
            let mutable off = 0
            while off < 512 && stop = 0 do
                let b0 = ptrRead8 (buf + off)
                if b0 = 0 then stop <- 1
                else if b0 <> 0xE5 then
                    let attr = ptrRead8 (buf + off + 11)
                    if attr &&& 0x0F <> 0x0F then
                        acc <- f acc (buf + off)
                off <- off + 32
            msgRelease sm
            if stop = 0 then
                clus <- fatReadEntry rd fatStart clus
    acc

// Find file by 11-byte name. Returns (cluster, size) via captured mutables.
let mutable dirFindClus = 0
let mutable dirFindSize = 0
let dirFind (rd: int -> int) (fatStart: int) (dataStart: int) (spc: int) (dirCluster: int) (name83: int) =
    dirFindClus <- 0
    dirFindSize <- 0
    let _ = dirFold rd fatStart dataStart spc dirCluster 0 (fun _ entry ->
        if dirFindClus = 0 && name83match entry name83 = 1 then
            let ch = ptrRead16 (entry + 20) &&& 0xFFFF
            let cl = ptrRead16 (entry + 26) &&& 0xFFFF
            dirFindClus <- (ch <<< 16) ||| cl
            dirFindSize <- ptrRead32 (entry + 28)
        0)
    ()

// Read file data into a page buffer. Returns bytes read or -1 on error.
let fatReadFile (rd: int -> int) (fatStart: int) (dataStart: int) (spc: int) (fileClus: int) (fileSize: int) (outBuf: int) =
    let rec readClusters clus bytesLeft outOff =
        if clus < 2 || clus >= 0x0FFFFFF8 || bytesLeft <= 0 then fileSize - bytesLeft
        else
            let rec readSectors si ok =
                if si >= spc || ok = 0 then ok
                else
                    let secLba = dataStart + (clus - 2) * spc + si
                    let sm = rd secLba
                    if sm <= 0 then 0
                    else
                        let p = msgPayload sm
                        let copyLen = if bytesLeft - si * 512 < 512 then bytesLeft - si * 512 else 512
                        let rec copyBytes bi =
                            if bi >= copyLen then ()
                            else
                                ptrWrite8 (outBuf + outOff + si * 512 + bi) (ptrRead8 (p + bi))
                                copyBytes (bi + 1)
                        copyBytes 0
                        msgRelease sm
                        readSectors (si + 1) 1
            let ok = readSectors 0 1
            if ok = 0 then -1
            else
                let nextClus = fatReadEntry rd fatStart clus
                readClusters nextClus (bytesLeft - spc * 512) (outOff + spc * 512)
    readClusters fileClus fileSize 0

// ============================================================================
// FAT32 write primitives
// ============================================================================

// Read-modify-write a FAT entry. Writes to all FAT copies.
let fatWriteEntry (rd: int -> int) (wr: int -> int -> int) (fatStart: int) (fatSz32: int) (numFats: int) (cluster: int) (value: int) =
    let fatOff = cluster * 4
    let secInFat = fatOff / 512
    let entOff = fatOff % 512
    let fm = rd (fatStart + secInFat)
    if fm <= 0 then 0
    else
        let buf = msgPayload fm
        let old = ptrRead32 (buf + entOff)
        ptrWrite32 (buf + entOff) ((old &&& 0xF0000000) ||| (value &&& 0x0FFFFFFF))
        let rec writeFats i ok =
            if i >= numFats || ok = 0 then ok
            else writeFats (i + 1) (wr (fatStart + i * fatSz32 + secInFat) buf)
        let result = writeFats 0 1
        msgRelease fm
        result

// Find free cluster (FAT entry == 0), mark as end-of-chain (0x0FFFFFFF).
let fatAllocCluster (rd: int -> int) (wr: int -> int -> int) (fatStart: int) (fatSz32: int) (numFats: int) =
    let rec scanSectors sec =
        if sec >= fatSz32 then -1
        else
            let fm = rd (fatStart + sec)
            if fm <= 0 then -1
            else
                let buf = msgPayload fm
                let rec scanEntries off =
                    if off >= 512 then -1
                    else
                        let cluster = (sec * 512 + off) / 4
                        if cluster >= 2 && ptrRead32 (buf + off) &&& 0x0FFFFFFF = 0 then cluster
                        else scanEntries (off + 4)
                let found = scanEntries 0
                msgRelease fm
                if found >= 2 then
                    let ok = fatWriteEntry rd wr fatStart fatSz32 numFats found 0x0FFFFFFF
                    if ok = 1 then found else -1
                else scanSectors (sec + 1)
    scanSectors 0

// Find free directory entry slot (first byte 0x00 or 0xE5).
// Returns (sectorLBA, offsetInSector) via captured mutables.
let mutable dirSlotLba = 0
let mutable dirSlotOff = 0
let dirFindFreeSlot (rd: int -> int) (fatStart: int) (dataStart: int) (spc: int) (dirCluster: int) =
    dirSlotLba <- 0
    dirSlotOff <- 0
    let rec walkClusters clus =
        if clus < 2 || clus >= 0x0FFFFFF8 then 0
        else
            let secLba = dataStart + (clus - 2) * spc
            let sm = rd secLba
            if sm <= 0 then 0
            else
                let buf = msgPayload sm
                let rec scan off =
                    if off >= 512 then -1
                    else
                        let b0 = ptrRead8 (buf + off)
                        if b0 = 0 || b0 = 0xE5 then off
                        else scan (off + 32)
                let found = scan 0
                msgRelease sm
                if found >= 0 then
                    dirSlotLba <- secLba
                    dirSlotOff <- found
                    1
                else walkClusters (fatReadEntry rd fatStart clus)
    walkClusters dirCluster

// Create a 32-byte directory entry at dirSlotLba/dirSlotOff
let dirWriteEntry (rd: int -> int) (wr: int -> int -> int) (name83: int) (fileSize: int) (firstClus: int) =
    let sm = rd dirSlotLba
    if sm <= 0 then 0
    else
        let buf = msgPayload sm
        let e = buf + dirSlotOff
        // Copy 11-byte name
        let rec cpName i =
            if i >= 11 then ()
            else
                ptrWrite8 (e + i) (ptrRead8 (name83 + i))
                cpName (i + 1)
        cpName 0
        ptrWrite8 (e + 11) 0x20  // ATTR_ARCHIVE
        // Zero reserved bytes
        let rec zr i =
            if i >= 20 then ()
            else (ptrWrite8 (e + i) 0; zr (i + 1))
        zr 12
        // Cluster high word
        ptrWrite16 (e + 20) ((firstClus >>> 16) &&& 0xFFFF)
        // Zero time/date fields at 22..25
        ptrWrite16 (e + 22) 0
        ptrWrite16 (e + 24) 0
        // Cluster low word
        ptrWrite16 (e + 26) (firstClus &&& 0xFFFF)
        // File size
        ptrWrite32 (e + 28) fileSize
        // Write sector back
        let ok = wr dirSlotLba buf
        msgRelease sm
        ok

// Top-level create-file: allocate clusters, write data, create dir entry
let fatWriteFile (rd: int -> int) (wr: int -> int -> int) (fatStart: int) (fatSz32: int) (numFats: int) (dataStart: int) (spc: int) (rootClus: int) (name83: int) (data: int) (dataLen: int) =
    // Allocate clusters and write data sector by sector
    let rec allocAndWrite bytesLeft dataOff prevClus firstClus =
        if bytesLeft <= 0 then firstClus
        else
            let c = fatAllocCluster rd wr fatStart fatSz32 numFats
            if c < 2 then -1
            else
                let firstClus2 = if firstClus = 0 then c else firstClus
                if prevClus > 0 then
                    let _ = fatWriteEntry rd wr fatStart fatSz32 numFats prevClus c
                    ()
                // Write cluster's sectors (spc sectors, but only fill what we have)
                let rec writeSectors si ok =
                    if si >= spc || ok = 0 then ok
                    else
                        let secBytes = bytesLeft - si * 512
                        if secBytes <= 0 then ok
                        else
                            let lba = dataStart + (c - 2) * spc + si
                            // Prepare a 512-byte sector buffer
                            let sbuf = pageAlloc ()
                            if sbuf = 0 then 0
                            else
                                memzero sbuf 512
                                let copyLen = if secBytes < 512 then secBytes else 512
                                memcpy sbuf (data + dataOff + si * 512) copyLen
                                let wok = wr lba sbuf
                                pageFree sbuf        // was leaked: one page per written sector
                                writeSectors (si + 1) wok   // was: only the cluster's first sector
                let wok = writeSectors 0 1
                if wok = 0 then -1
                else allocAndWrite (bytesLeft - spc * 512) (dataOff + spc * 512) c firstClus2
    let firstClus = allocAndWrite dataLen 0 0 0
    if firstClus >= 2 then
        let fok = dirFindFreeSlot rd fatStart dataStart spc rootClus
        if fok = 1 then
            dirWriteEntry rd wr name83 dataLen firstClus
        else 0
    else 0

// After allocating clusters: mark the FSInfo free-cluster count and
// next-free hint unknown (0xFFFFFFFF, allowed by the spec) rather than leave
// them stale (fsck.fat: "Free cluster summary wrong"). 1 = written.
let fat32FsInfoInvalidate (rd: int -> int) (wr: int -> int -> int) (fsInfoSec: int) =
    if fsInfoSec = 0 || fsInfoSec = 0xFFFF then 0
    else
        let m = rd fsInfoSec
        if m <= 0 then 0
        else
            let p = msgPayload m
            let ok =
                if ptrRead32 p = 0x41615252 && ptrRead32 (p + 484) = 0x61417272 then
                    ptrWrite32 (p + 488) 0xFFFFFFFF
                    ptrWrite32 (p + 492) 0xFFFFFFFF
                    wr fsInfoSec p
                else 0
            msgRelease m
            ok

// Sector read for the FAT code: a 512-byte msg (caller releases), 0 on error
let fat32SecMsg (h: int) (lba: int) =
    let m = msgAlloc 512
    if m = 0 then 0
    elif bdevRead512 h lba (msgPayload m) = 0 then m
    else
        msgRelease m
        0

let fat32SecWrite (h: int) (lba: int) (src: int) =
    if bdevWrite512 h lba src = 0 then 1 else 0

// partRing delivers (partition index + 1) once the block driver is up; 0 = none
let fat32Open (partRing: int) =
    let v = sync (Recv partRing) 0
    if v > 0 then bdevOpen (v - 1) else 0

// FAT32 filesystem process — all state is local (supports multiple instances)
let fat32Proc (tag: string) (partRing: int) =
    let h = fat32Open partRing
    if h = 0 then
        putS "[FAT32] "
        putS tag
        putS " no block device\n"
    else
    let rd = fun lba -> fat32SecMsg h lba
    let wr = fun lba src -> fat32SecWrite h lba src

    // Read BPB (sector 0)
    let msg0 = rd 0
    if msg0 > 0 then
        let bpb = msgPayload msg0
        let spc = ptrRead8 (bpb + 13)
        let reserved = ptrRead16 (bpb + 14) &&& 0xFFFF
        let numFats = ptrRead8 (bpb + 16)
        let fatSz32 = ptrRead32 (bpb + 36)
        let rootClus = ptrRead32 (bpb + 44)
        let fsInfoSec = ptrRead16 (bpb + 48) &&& 0xFFFF
        let fatStart = reserved
        let dataStart = reserved + numFats * fatSz32
        msgRelease msg0

        putS "[FAT32] "
        putS tag
        putS " spc="
        putd spc
        putS " fat="
        putd fatStart
        putS " data="
        putd dataStart
        putS " root="
        putd rootClus
        nl ()

        // --- List root directory ---
        putS "[FAT32] "
        putS tag
        putS " dir:\n"
        let _ = dirFold rd fatStart dataStart spc rootClus 0 (fun _ entry ->
            let mutable ni = 0
            while ni < 11 do
                putc (ptrRead8 (entry + ni))
                ni <- ni + 1
            putc 32
            let ch = ptrRead16 (entry + 20) &&& 0xFFFF
            let cl = ptrRead16 (entry + 26) &&& 0xFFFF
            putd ((ch <<< 16) ||| cl); putc 32; putd (ptrRead32 (entry + 28)); nl ()
            0)

        // --- Read HELLO.TXT ---
        // Build "HELLO   TXT" in a temp buffer
        let helloName = pageAlloc ()
        if helloName <> 0 then
            ptrWrite8 helloName 0x48        // H
            ptrWrite8 (helloName + 1) 0x45  // E
            ptrWrite8 (helloName + 2) 0x4C  // L
            ptrWrite8 (helloName + 3) 0x4C  // L
            ptrWrite8 (helloName + 4) 0x4F  // O
            ptrWrite8 (helloName + 5) 0x20  // space
            ptrWrite8 (helloName + 6) 0x20
            ptrWrite8 (helloName + 7) 0x20
            ptrWrite8 (helloName + 8) 0x54  // T
            ptrWrite8 (helloName + 9) 0x58  // X
            ptrWrite8 (helloName + 10) 0x54 // T

            dirFind rd fatStart dataStart spc rootClus helloName
            if dirFindClus > 0 then
                let outBuf = pageAlloc ()
                if outBuf <> 0 then
                    memzero outBuf 4096
                    let bytesRead = fatReadFile rd fatStart dataStart spc dirFindClus dirFindSize outBuf
                    if bytesRead >= 0 then
                        putS "[FAT32] "
                        putS tag
                        putS " HELLO.TXT ("
                        putd dirFindSize
                        putS "B): "
                        let rec printChars fi =
                            if fi < dirFindSize && fi < 80 then
                                putc (ptrRead8 (outBuf + fi))
                                printChars (fi + 1)
                        printChars 0
                        nl ()
                    else
                        putS "[FAT32] "
                        putS tag
                        putS " read error\n"
            else
                putS "[FAT32] "
                putS tag
                putS " file not found\n"

            // --- Create WORLD.TXT ---
            // Build "WORLD   TXT" 8.3 name
            let worldName = helloName + 16
            ptrWrite8 worldName 0x57        // W
            ptrWrite8 (worldName + 1) 0x4F  // O
            ptrWrite8 (worldName + 2) 0x52  // R
            ptrWrite8 (worldName + 3) 0x4C  // L
            ptrWrite8 (worldName + 4) 0x44  // D
            ptrWrite8 (worldName + 5) 0x20  // space
            ptrWrite8 (worldName + 6) 0x20
            ptrWrite8 (worldName + 7) 0x20
            ptrWrite8 (worldName + 8) 0x54  // T
            ptrWrite8 (worldName + 9) 0x58  // X
            ptrWrite8 (worldName + 10) 0x54 // T

            let worldData = "hello from fat32 write"
            // the bytes go through a raw buffer (the same page, past the name)
            let worldAddr = helloName + 64
            let worldLen = int (strCopyBytes worldData (kptrOf (int64 worldAddr)) 22<bytes>)
            let wResult = fatWriteFile rd wr fatStart fatSz32 numFats dataStart spc rootClus worldName worldAddr worldLen
            if wResult > 0 then
                putS "[FAT32] "
                putS tag
                putS " created WORLD.TXT\n"
                let _ = fat32FsInfoInvalidate rd wr fsInfoSec
                ()
            else
                putS "[FAT32] "
                putS tag
                putS " write failed\n"

            // --- Re-list directory ---
            putS "[FAT32] "
            putS tag
            putS " dir2:\n"
            let _ = dirFold rd fatStart dataStart spc rootClus 0 (fun _ entry ->
                let rec putName i = if i < 11 then (putc (ptrRead8 (entry + i)); putName (i + 1))
                putName 0; putc 32
                let ch = ptrRead16 (entry + 20) &&& 0xFFFF
                let cl = ptrRead16 (entry + 26) &&& 0xFFFF
                putd ((ch <<< 16) ||| cl); putc 32; putd (ptrRead32 (entry + 28)); nl ()
                0)

            // --- Re-read WORLD.TXT to verify ---
            dirFind rd fatStart dataStart spc rootClus worldName
            if dirFindClus > 0 then
                let outBuf2 = pageAlloc ()
                if outBuf2 <> 0 then
                    memzero outBuf2 4096
                    let bytesRead2 = fatReadFile rd fatStart dataStart spc dirFindClus dirFindSize outBuf2
                    if bytesRead2 >= 0 then
                        putS "[FAT32] "
                        putS tag
                        putS " WORLD.TXT ("
                        putd dirFindSize
                        putS "B): "
                        let rec printChars2 fi =
                            if fi < dirFindSize && fi < 80 then
                                putc (ptrRead8 (outBuf2 + fi))
                                printChars2 (fi + 1)
                        printChars2 0
                        nl ()
                    else
                        putS "[FAT32] "
                        putS tag
                        putS " read error\n"
            else
                putS "[FAT32] "
                putS tag
                putS " WORLD.TXT not found\n"

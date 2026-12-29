module LogExport

// Only scripts/make_usb_image.sh -l provisions this layout. No general ESP
// write capability escapes the worker. A route is tied to a USB generation;
// removal fails pending commands and cannot redirect them to a new device.
let private archiveBytes = 4194304
let private reportBytes = 16777216
let private chunk = 131072
let private maxEntries = logPersistRecords
let private add p i = kAdd p (i * 1<bytes>)
let private sectors n = (n + 511) / 512
let private pages n = (n + 4095) / 4096
let private free p n = pageFreeContiguousK p (pages n * 1<pages>)
let private epoch p = kRd64 p 8<bytes>
let private bump p = kWr64 p 8<bytes> (epoch p + 1L)

// Three independent rtWatch rows in a shared page: USB media (+ bitmap),
// request submission and status. A viewer acknowledges only its own epoch.
let mutable private shared = kptrNull
let private submissions () = kAdd shared (rtWatchBytes + 8<bytes>)
let private updates () = kAdd (submissions ()) rtWatchBytes
let private seen () = rtWatchBytes + int (selfPid ()) * 8<bytes>
let mutable private destination = -1
let mutable private resultCode = 0
let mutable private pending = kptrNull

let status () =
    if kIsNull shared then "USB export unavailable"
    else
        let w = updates ()
        spinLockK w
        let code = resultCode
        kWr64 w (seen ()) (epoch w)
        spinUnlockK w
        match code with
        | 1 -> "USB ready: RBTDIAG.TXT"
        | 2 -> "Exporting to USB..."
        | 3 -> "Saved USB: RBTDIAG.TXT"
        | 4 -> "Export incomplete: USB removed or I/O error"
        | 5 -> "Export incomplete: log records overwritten"
        | 6 -> "Export incomplete: report exceeds 16 MiB"
        | 7 -> "USB archive failed: I/O or memory error"
        | 8 -> "USB not provisioned or invalid (make_usb_image.sh -l)"
        | 9 -> "Export failed: no memory"
        | 10 -> "USB ready: previous boot recovered"
        | 11 -> "USB archive damaged: no valid checkpoint"
        | _ -> "No log USB (make_usb_image.sh -l)"

let changed () =
    if kIsNull shared then Never
    else
        let w = updates ()
        WatchChanged (w, kRd64 w (seen ()))

let private releaseRequest req =
    if not (kIsNull req) then free req (24 + kRd32 req 8<bytes> * 8)

let private publish dev code complete =
    let w = updates ()
    spinLockK w
    destination <- dev
    // Removal and submission linearize on this lock. Even a request that
    // raced the last connected check must be released and reported failed.
    let req = if complete || dev < 0 then pending else kptrNull
    if not (kIsNull req) then pending <- kptrNull
    if dev < 0 && not (kIsNull req) then resultCode <- 4
    elif code = 0 && resultCode = 4 then ()
    elif kIsNull pending then resultCode <- code
    bump w
    spinUnlockK w
    rtWatchWake w
    releaseRequest req

// Single outstanding request, including the target generation. Never pass a
// viewer heap array or closure across processes. Copy outside the spinlock.
let request (kind: string) (source: int) (seqs: int64[]) =
    let mode = if kind = "all" then 1 elif kind = "selected" then 2 elif kind = "filtered" then 3 else 0
    let n = seqs.Length
    if kIsNull shared || destination < 0 || not (kIsNull pending) || mode = 0 ||
       source < 0 || source > 2 || n > maxEntries || (mode = 1) <> (n = 0) then false
    else
        let dev = destination
        let size = 24 + n * 8
        let req = pageAllocContiguousK (pages size)
        if not (kIsNull req) then
            kWr32 req 0<bytes> mode
            kWr32 req 4<bytes> source
            kWr32 req 8<bytes> n
            kWr32 req 12<bytes> dev
            kWr64 req 16<bytes> (LogReader.bootId source)
            for i = 0 to n - 1 do kWr64 req (24<bytes> + i * 8<bytes>) seqs.[i]
        let w = updates ()
        let q = submissions ()
        spinLockK w
        let accepted = dev >= 0 && destination = dev && kIsNull pending && not (kIsNull req)
        if accepted then
            pending <- req
            resultCode <- 2
            bump q
        elif kIsNull req && kIsNull pending then resultCode <- 9
        bump w
        spinUnlockK w
        rtWatchWake w
        if accepted then rtWatchWake q
        elif not (kIsNull req) then free req size
        accepted

let private has p offset (s: string) =
    let mutable i = 0
    while i < s.Length && kRd8 p ((offset + i) * 1<bytes>) = int s.[i] do i <- i + 1
    i = s.Length

// The image builder always writes a single ESP at LBA 2048 (MBR or GPT).
// Reject hybrid/overlapping tables, altered geometry and unbounded offsets.
let private espLength h buf =
    let p = bufAddrPtr buf
    let rd lba n = bdevIo h BDEV_READ lba n buf 0 = 0
    let mutable len = 0L
    if rd 0 1 && kRd16 p 510<bytes> &&& 65535 = 0xAA55 && kRd8 p 466<bytes> = 0 &&
       kRd8 p 482<bytes> = 0 && kRd8 p 498<bytes> = 0 then
        let kind = kRd8 p 450<bytes>
        if kind = 0xEF && kRd32 p 454<bytes> = 2048 then len <- u32ToI64 (kRd32 p 458<bytes>)
        elif kind = 0xEE && rd 1 1 && gptHeaderOk p = 1 && kRd64 p 24<bytes> = 1L &&
             kRd64 p 72<bytes> = 2L && kRd32 p 80<bytes> = 128 && kRd32 p 84<bytes> = 128 then
            let crc = kRd32 p 88<bytes>
            let last = kRd64 p 48<bytes>
            if rd 2 32 && u32ToI64 (Mem.crc32 p 16384<bytes>) = u32ToI64 crc &&
               gptIsEsp p = 1 && kRd64 p 32<bytes> = 2048L && kRd64 p 40<bytes> <= last then
                len <- kRd64 p 40<bytes> - 2047L
                for i = 1 to 127 do
                    if gptIsUnused (add p (128 * i)) = 0 then len <- 0L
    if len >= 65536L && len <= 268435456L && len + 2048L <= hBlocks64 h then int len else 0

let private contiguous h buf fat first count =
    let p = bufAddrPtr buf
    let mutable cl = first
    let stop = first + count
    let mutable ok = true
    while ok && cl < stop do
        let start = cl / 128
        let n = min (chunk / 512) ((stop + 127) / 128 - start)
        ok <- bdevIo h BDEV_READ (fat + start) n buf 0 = 0
        let limit = min stop ((start + n) * 128)
        while ok && cl < limit do
            let next = kRd32 p ((cl - start * 128) * 4<bytes>) &&& 0x0FFFFFFF
            ok <- if cl + 1 = stop then next >= 0x0FFFFFF8 else next = cl + 1
            cl <- cl + 1
    ok

type private File = { Start: int; Capacity: int }
type private Disk = { Dev: int; Handle: int; Buf: int; Files: File[] }

let private provisioned h buf =
    let len = espLength h buf
    let p = bufAddrPtr buf
    let rd lba = bdevIo h BDEV_READ lba 1 buf 0 = 0
    if len = 0 || not (rd 2048) || fatBpbIsFat32K p <> 1 || not (has p 71 "RBT-ESP    ") ||
       kRd16 p 11<bytes> <> 512 || kRd8 p 13<bytes> <> 1 || kRd16 p 14<bytes> <> 32 ||
       kRd8 p 16<bytes> <> 2 || kRd32 p 32<bytes> <> len || kRd32 p 44<bytes> <> 2 ||
       kRd16 p 40<bytes> <> 0 || kRd16 p 510<bytes> &&& 65535 <> 0xAA55 then None
    else
        let fat = 2048 + 32
        let size = kRd32 p 36<bytes>
        let root = fat + 2 * size
        if size < 1 || size > len / 2 || root >= 2048 + len ||
           int64 size * 128L < int64 (2048 + len - root + 2) || not (rd root) then None
        else
            let names = [| "RBTLOG0 BIN"; "RBTLOG1 BIN"; "RBTLOG2 BIN"; "RBTDIAG TXT" |]
            let clusters = Array.zeroCreate<int> 4
            let files = Array.init 4 (fun i -> { Start = 0; Capacity = if i = 3 then reportBytes else archiveBytes })
            let mutable valid = true
            let mutable off = 0
            while off < 512 && kRd8 p (off * 1<bytes>) <> 0 do
                let e = add p off
                for i = 0 to 3 do
                    if has e 0 names.[i] then
                        let cl = (kRd16 e 20<bytes> <<< 16) ||| (kRd16 e 26<bytes> &&& 0xFFFF)
                        let bytes = files.[i].Capacity + 1536
                        if clusters.[i] <> 0 || kRd8 e 11<bytes> <> 32 || kRd32 e 28<bytes> <> bytes ||
                           cl < 3 || cl > 2048 + len - root + 2 - bytes / 512 then valid <- false
                        else clusters.[i] <- cl
                off <- off + 32
            let mutable endLba = root + 1
            for i = 0 to 3 do
                let cl = clusters.[i]
                let lba = root + cl - 2
                let count = files.[i].Capacity / 512 + 3
                let name = names.[i].Substring(0, 7) + "." + names.[i].Substring(8)
                valid <- valid && cl >= 3 && lba >= endLba && rd lba && has p 0 ("RBT LOG STORAGE v1: " + name) &&
                         rd (lba + count - 1) && has p 0 ("RBT END STORAGE v1: " + name) &&
                         contiguous h buf fat cl count && contiguous h buf (fat + size) cl count
                files.[i] <- { Start = lba + 1; Capacity = files.[i].Capacity }
                endLba <- lba + count
            if valid then Some files else None

// File.Start is the commit sector. The two immutable ownership sectors are
// outside this range. Nothing in the worker can write a FAT or directory.
let private transfer disk index op offset count =
    let file = disk.Files.[index]
    offset >= 0 && count > 0 && count <= chunk / 512 && offset + count <= 1 + file.Capacity / 512 &&
    bdevIo disk.Handle op (file.Start + offset) count disk.Buf 0 = 0

let private flush disk = bdevFlush disk.Handle = 0
let private crcOk p len crc = u32ToI64 (Mem.crc32 p (len * 1<bytes>)) = u32ToI64 crc
let private recordSize a b = (32 + a + b + 7) &&& ~~~7

// Validate lengths *before* walking USB-supplied fields. The immutable reader
// gets exactly the same packed representation as the checkpoint writer.
let private validText p n =
    let mutable i = 0
    let mutable need = 0
    let mutable lo = 128
    let mutable hi = 191
    let mutable ok = true
    while ok && i < n do
        let c = kRd8 p (i * 1<bytes>)
        if need > 0 then
            ok <- c >= lo && c <= hi
            need <- need - 1
            lo <- 128
            hi <- 191
        elif c < 128 then ok <- c >= 32 && c <> 127
        elif c < 194 || c > 244 then ok <- false
        else
            need <- if c < 224 then 1 elif c < 240 then 2 else 3
            // No overlong encodings, surrogates or values past U+10FFFF.
            if c = 224 then lo <- 160
            elif c = 237 then hi <- 159
            elif c = 240 then lo <- 144
            elif c = 244 then hi <- 143
        i <- i + 1
    ok && need = 0

let private validRecords data bytes count =
    let mutable off = 0
    let mutable i = 0
    while i < count && off <= bytes - 32 do
        let p = add data off
        let a = kRd32 p 24<bytes>
        let b = kRd32 p 28<bytes>
        let level = kRd32 p 16<bytes>
        if a < 1 || a > 48 || b < 0 || b > 512 || level < 0 || level > 5 || kRd64 p 0<bytes> < 0L ||
           recordSize a b > bytes - off || not (validText (add p 32) a && validText (add p (32 + a)) b) then off <- bytes + 1
        else off <- off + recordSize a b
        i <- i + 1
    i = count && off = bytes

type private Header = { Serial: int64; Boot: int64; First: int64; Count: int; Bytes: int; Crc: int; Nonce: int64 }
type private ReadFailure = Damaged | Unreadable
let private magic = "RBTLOG01"
let private readHeader disk i =
    let p = bufAddrPtr disk.Buf
    if not (transfer disk i BDEV_READ 0 1) then Error Unreadable
    elif kRd64 p 0<bytes> = 0L then Ok None
    elif not (has p 0 magic && crcOk p 56 (kRd32 p 56<bytes>)) then Error Damaged
    else
        let h = { Serial = kRd64 p 8<bytes>; Boot = kRd64 p 16<bytes>; First = kRd64 p 24<bytes>
                  Count = kRd32 p 32<bytes>; Bytes = kRd32 p 36<bytes>; Crc = kRd32 p 40<bytes>; Nonce = kRd64 p 48<bytes> }
        if h.Serial < 1L || h.Serial > 4611686018427387903L || h.Boot <= 0L ||
           h.Count <= 0 || h.Count > maxEntries || h.Bytes < h.Count * 32 || h.Bytes > archiveBytes ||
           h.First < 0L || h.First > 0x4000000000000000L then Error Damaged
        else Ok (Some h)

let private load disk index h =
    let data = pageAllocContiguousK (pages h.Bytes)
    if kIsNull data then Error Unreadable
    else
        let mutable pos = 0
        let mutable ok = true
        while ok && pos < h.Bytes do
            let n = min chunk (h.Bytes - pos)
            ok <- transfer disk index BDEV_READ (1 + pos / 512) (sectors n)
            if ok then kCopy (add data pos) (bufAddrPtr disk.Buf) (n * 1<bytes>)
            pos <- pos + n
        let valid = ok && crcOk data h.Bytes h.Crc && validRecords data h.Bytes h.Count
        let needed = valid && LogReader.bootId LogReader.previous = 0L
        let adopted = needed && LogReader.installPrevious h.Boot h.First h.Count data h.Bytes
        if not adopted then free data h.Bytes
        if not ok || (needed && not adopted) then Error Unreadable
        elif valid then Ok ()
        else Error Damaged

// Keep the newest good checkpoint from the preceding boot untouched. The
// other two files alternate. Only the changed suffix of each copy is sent.
// A torn suffix/header cannot invalidate the other committed checkpoint.
type private Journal =
    { Data: KPtr; Saved: int[]; Reserved: int; mutable Target: int; mutable Serial: int64
      mutable First: int64; mutable Count: int; mutable Bytes: int; mutable Crc: int }

let private recover disk data =
    let headers = Array.init 3 (fun i -> readHeader disk i)
    let mutable bad = false
    let mutable readable = true
    let mutable serial = 0L
    let mutable best = -1
    let mutable searching = true
    while searching do
        let mutable maxSerial = 0L
        for i = 0 to 2 do
            match headers.[i] with
            | Error Unreadable -> readable <- false
            | Error Damaged -> bad <- true
            | Ok (Some h) ->
                serial <- max serial h.Serial
                // Boot numbers can restart at one after power loss. A replug,
                // unlike a cold boot, also has the very same start tick.
                if h.Serial > maxSerial && (h.Boot <> LogReader.bootId LogReader.current || h.Nonce <> logStartTicks) then
                    best <- i
                    maxSerial <- h.Serial
            | Ok None -> ()
        if best < 0 || not readable then searching <- false
        else
            match headers.[best] with
            | Ok (Some h) ->
                match load disk best h with
                | Ok () -> searching <- false
                | Error reason ->
                    headers.[best] <- Error reason
                    best <- -1
            | _ -> searching <- false
    let journal =
        { Data = data; Saved = Array.zeroCreate<int> 3; Reserved = best; Target = (best + 1) % 3
          Serial = serial; First = 0L; Count = 0; Bytes = 0; Crc = Mem.crc32Init }
    struct (journal, bad && best < 0, readable)

let private append j (e: LogReader.Entry) =
    let p = add j.Data j.Bytes
    let a = strCopyBytes (LogReader.redactExport e.Source) (add p 32) 48<bytes>
    let b = strCopyBytes (LogReader.redactExport e.Text) (kAdd p (32<bytes> + a)) 512<bytes>
    let size = recordSize (int a) (int b)
    kWr64 p 0<bytes> e.Us
    kWr32 p 8<bytes> e.Cpu
    kWr32 p 12<bytes> e.Pid
    kWr32 p 16<bytes> e.Level
    kWr32 p 20<bytes> e.EventId
    kWr32 p 24<bytes> (int a)
    kWr32 p 28<bytes> (int b)
    let used = 32<bytes> + a + b
    kZero (kAdd p used) (size * 1<bytes> - used)
    j.Bytes <- j.Bytes + size
    j.Count <- j.Count + 1

let private commit disk j =
    let i = j.Target
    let p = bufAddrPtr disk.Buf
    let mutable pos = (j.Saved.[i] / 512) * 512
    let mutable ok = true
    while ok && pos < j.Bytes do
        let n = min chunk (j.Bytes - pos)
        kCopy p (add j.Data pos) (n * 1<bytes>)
        kZero (add p n) ((sectors n * 512 - n) * 1<bytes>)
        ok <- transfer disk i BDEV_WRITE (1 + pos / 512) (sectors n)
        pos <- pos + n
    if ok && flush disk then
        kZero p 512<bytes>
        strCopyBytes magic p 8<bytes> |> ignore
        kWr64 p 8<bytes> (j.Serial + 1L)
        kWr64 p 16<bytes> (LogReader.bootId LogReader.current)
        kWr64 p 24<bytes> j.First
        kWr32 p 32<bytes> j.Count
        kWr32 p 36<bytes> j.Bytes
        kWr32 p 40<bytes> (Mem.crc32Finish j.Crc)
        kWr64 p 48<bytes> logStartTicks
        kWr32 p 56<bytes> (Mem.crc32 p 56<bytes>)
        ok <- transfer disk i BDEV_WRITE 0 1 && flush disk
        if ok then
            j.Saved.[i] <- j.Bytes
            j.Serial <- j.Serial + 1L
            j.Target <- (i + 1) % 3
            if j.Target = j.Reserved then j.Target <- (j.Target + 1) % 3
        ok
    else false

let private checkpoint disk j =
    let stop = LogReader.head LogReader.current
    let mutable seq = max (j.First + int64 j.Count) (LogReader.oldest LogReader.current)
    let mutable from = j.Bytes
    while seq < stop do
        match LogReader.read LogReader.current seq with
        | None -> ()
        | Some entry ->
            if seq <> j.First + int64 j.Count || j.Count = maxEntries || j.Bytes > archiveBytes - 592 then
                // Keep the most recent half when rolling a full window. After a
                // reader overrun, never imply missing sequence IDs were saved.
                let mutable skip = 0
                let mutable dropped = 0
                if seq = j.First + int64 j.Count then
                    while dropped < j.Count / 2 do
                        let p = add j.Data skip
                        skip <- skip + recordSize (kRd32 p 24<bytes>) (kRd32 p 28<bytes>)
                        dropped <- dropped + 1
                else
                    skip <- j.Bytes
                    dropped <- j.Count
                j.Count <- j.Count - dropped
                j.Bytes <- j.Bytes - skip
                if j.Bytes > 0 then kCopy j.Data (add j.Data skip) (j.Bytes * 1<bytes>)
                j.First <- seq - int64 j.Count
                for i = 0 to 2 do j.Saved.[i] <- 0
                j.Crc <- Mem.crc32Init
                from <- 0
            append j entry
        seq <- seq + 1L
    if from = j.Bytes then true
    else
        j.Crc <- Mem.crc32Update j.Crc (add j.Data from) ((j.Bytes - from) * 1<bytes>)
        commit disk j

// One Linux-readable text bundle with named sections. Commit only after the
// final flush. Blank the entire old tail, including any interrupted export,
// so saving a selection can never expose the previous report alongside it.
let private report disk req =
    let p = bufAddrPtr disk.Buf
    let header text =
        kFill32 p 128 0x20202020
        strCopyBytes text p 511<bytes> |> ignore
        kWr8 p 511<bytes> 10
        transfer disk 3 BDEV_WRITE 0 1 && flush disk
    let mutable code = 3
    let mutable used = 0
    let mutable pos = 0
    let send () =
        if transfer disk 3 BDEV_WRITE (1 + pos / 512) (chunk / 512) then pos <- pos + chunk
        else code <- 4
        used <- 0
    let line (s: string) =
        if code = 3 then
            let text = LogReader.redactExport s
            let n = int (strByteLen text)
            if n >= chunk || pos + used + n + 1 > reportBytes then code <- 6
            else
                let mutable i = 0
                if n >= chunk - used then
                    // Flush a partial chunk on a sector boundary. Preserve the
                    // unaligned tail so a UTF-8 character is never split/lost.
                    let bytes = used / 512 * 512
                    if bytes > 0 then
                        if transfer disk 3 BDEV_WRITE (1 + pos / 512) (bytes / 512) then
                            used <- used - bytes
                            if used > 0 then kCopy p (add p bytes) (used * 1<bytes>)
                            pos <- pos + bytes
                        else code <- 4
                    if n >= chunk - used then code <- 6
                if code = 3 then
                    strCopyBytes text (add p used) (n * 1<bytes>) |> ignore
                    i <- used
                    used <- used + n
                    while i < used do
                        let c = kRd8 p (i * 1<bytes>)
                        if c < 32 || c = 127 then kWr8 p (i * 1<bytes>) 32
                        i <- i + 1
                    kWr8 p (used * 1<bytes>) 10
                    used <- used + 1
    let mode = kRd32 req 0<bytes>
    let source = kRd32 req 4<bytes>
    let entries src =
        let boot = LogReader.bootId src
        let title = if src = 0 then "current.log" elif src = 1 then "previous.log" else "crash.txt"
        line ("--- " + title + " ---")
        if mode <> 1 && boot <> kRd64 req 16<bytes> then code <- 5
        elif boot = 0L then line "(unavailable)"
        else
            let first = LogReader.oldest src
            let count = if mode = 1 then int (LogReader.head src - first) else kRd32 req 8<bytes>
            line ("Boot #" + string boot + " | records: " + string count + " | older records overwritten: " + string first)
            let mutable i = 0
            while code = 3 && i < count do
                let seq = if mode = 1 then first + int64 i else kRd64 req (24<bytes> + i * 8<bytes>)
                match LogReader.read src seq with
                | Some e when e.Boot = boot ->
                    // Symbolication consumes the crash lines verbatim, without
                    // a timestamp/subsystem prefix before the register names.
                    line (if src = LogReader.crash then e.Text else LogReader.format e)
                | _ -> code <- 5
                i <- i + 1
    if not (header "INCOMPLETE - do not use this report") then code <- 4
    else
        if mode = 1 then
            entries LogReader.current
            entries LogReader.previous
            entries LogReader.crash
        else entries source
        for i = 0 to LogDiagnostics.sections.Length - 1 do
            if code = 3 then
                line ("--- " + LogDiagnostics.sections.[i] + " ---")
                for row in LogDiagnostics.snapshot i do line row
        line "--- End of report ---"
        while code = 3 && pos < reportBytes do
            let n = min chunk (reportBytes - pos)
            while used < n && used % 4 <> 0 do
                kWr8 p (used * 1<bytes>) 32
                used <- used + 1
            kFill32 (add p used) ((n - used) / 4) 0x20202020
            kWr8 p ((n - 1) * 1<bytes>) 10
            if n = chunk then send ()
            elif transfer disk 3 BDEV_WRITE (1 + pos / 512) (n / 512) then pos <- pos + n
            else code <- 4
        let label = if mode = 1 then "all" elif mode = 2 then "selected" else "filtered"
        if code = 3 && not (flush disk && header ("COMPLETE - redacted RBT diagnostics: " + label)) then code <- 4
    code

let private workEvent media queue = Choose (WatchChanged (shared, media), WatchChanged (submissions (), queue))

let private serve disk =
    let data = pageAllocContiguousK (pages archiveBytes)
    let mutable ok = not (kIsNull data)
    if ok then
        let warm = LogReader.bootId LogReader.previous <> 0L
        let struct (j, damaged, readable) = recover disk data
        let code = if damaged then 11 elif not warm && LogReader.bootId LogReader.previous <> 0L then 10 else 1
        if readable then publish disk.Dev code false
        let mutable cursor = logRingPos
        ok <- readable && checkpoint disk j
        while ok && usbMediaPresent disk.Dev do
            let media = epoch shared
            let queue = epoch (submissions ())
            let req = pending
            if not (kIsNull req) then
                let result = if kRd32 req 12<bytes> = disk.Dev then report disk req else 4
                publish disk.Dev result true
            elif usbMediaPresent disk.Dev then
                let work = workEvent media queue
                if cursor = logRingPos then syncUntil (Choose (work, Proc.logChangeEvent cursor)) deadlineNever |> ignore
                // A one-shot write-back deadline is armed only after a change.
                // USB events and user requests interrupt it immediately.
                elif syncUntil work (deadlineInMs 2000L<ms>) = NOT_READY then
                    cursor <- logRingPos
                    ok <- checkpoint disk j
        free data archiveBytes
    publish -1 (if ok then 0 else 7) true

let private worker () =
    let buf = bdevBufAlloc chunk
    if buf = 0 then publish -1 9 false
    else
        let mutable scanned = 0L
        while true do
            let media = epoch shared
            let mutable dev = 0
            while dev < bdevMax do
                let bit = 1L <<< dev
                if scanned &&& bit = 0L && usbMediaPresent dev then
                    scanned <- scanned ||| bit
                    if bdevKind dev = BDEV_USB && bdevBlockSize dev = 512 && bdevFlags dev &&& BDEV_READ_ONLY = 0 then
                        let h = bdevOpenRaw dev true
                        if h <> 0 then
                            match provisioned h buf with
                            | Some files when usbMediaPresent dev -> serve { Dev = dev; Handle = h; Buf = buf; Files = files }
                            | _ -> publish -1 8 false
                            bdevClose h
                        else publish -1 7 false
                    else publish -1 8 false
                dev <- dev + 1
            syncUntil (WatchChanged (shared, media)) deadlineNever |> ignore

// Called once by the desktop composer before starting any USB block adapter.
let start () =
    let p = pageAllocK ()
    if not (kIsNull p) then
        kZero p 4096<bytes>
        shared <- p
        usbBlkWatchMedia p
        if Rt.spawnWith "log-export" 0 (Rt.heapSize 4194304L<bytes>) 0L<bytes> () worker = 0<pid> then
            usbBlkWatchMedia kptrNull
            shared <- kptrNull
            pageFreeK p

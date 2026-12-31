module LogCrash

// Single writer: the first-fault winner on the emergency stack. The reader
// is on the *next* boot. No heap pointers, locks or dependency on log commit.
// 64 KiB: magic/version, checksum, boot, us, APIC ID, PID, row count,
// UTF-8 rows growing up, absolute u16 end offsets growing down.
[<Literal>]
let private magic = 0x5242544352534801L
[<Literal>]
let private dataStart = 48
let private rowEnd (i: int) = (65534 - i * 2) * 1<bytes>
let private checksum p =
    let mutable h = 1469598103934665603L
    let mutable off = 16
    while off < 65536 do
        h <- (h ^^^ kRd64 p (off * 1<bytes>)) * 1099511628211L
        off <- off + 8
    h

let mutable private image = 0L
let mutable private imageBytes = 0L
let mutable private build = 0L
let mutable private buildHi = 0L
let mutable private retained = 0L
let mutable private retainedRows = 0
let buildId () = build
let buildIdHi () = buildHi
let bootId () = retained
let head () = int64 retainedRows
let cpu () = if retained = 0L then 0 else kRd32 logCrashBase 32<bytes>
let pid () = if retained = 0L then 0 else kRd32 logCrashBase 36<bytes>
let us () =
    if retained = 0L then 0L
    else kRd64 logCrashBase 24<bytes> / max 1L (int64 (kRd32 logCrashBase 44<bytes>))

let init () =
    // osimg seals the unrelocated PE and image.map in the unused DOS stub.
    image <- int64 (bootImageBase ())
    imageBytes <- int64 (bootImageBytes ())
    if image > 0L && imageBytes >= 96L then
        let pe = kvaOfPaddr (paddrOf image)
        if kRd16 pe 0<bytes> = 0x5A4D then
            build <- kRd64 pe 64<bytes>
            buildHi <- kRd64 pe 72<bytes>
    let p = logCrashBase
    if p <> kptrNull then
        if logPersistOn <> 0 && logBootCount > 1 && kRd64 p 0<bytes> = magic &&
           kRd64 p 16<bytes> = int64 logBootCount - 1L && kRd64 p 8<bytes> = checksum p then
            let rows = kRd32 p 40<bytes>
            let mutable ok = rows > 0 && rows <= (65536 - dataStart) / 3
            let mutable start = dataStart
            let mutable i = 0
            while ok && i < rows do
                let stop = kRd16 p (rowEnd i)
                ok <- stop > start && stop <= 65536 - rows * 2
                start <- stop
                i <- i + 1
            if ok then
                retained <- kRd64 p 16<bytes>
                retainedRows <- rows
        // Consume the seal, not the data: readers keep the validated rows
        // until the next panic, but a normal reboot must not resurrect them.
        kWr64 p 0<bytes> 0L

let read (seq: int64) =
    if seq < 0L || seq >= int64 retainedRows then None
    else
        let i = int seq
        let start = if i = 0 then dataStart else kRd16 logCrashBase (rowEnd (i - 1))
        let stop = kRd16 logCrashBase (rowEnd i)
        Some (strFromBytes (kAdd logCrashBase (start * 1<bytes>)) ((stop - start) * 1<bytes>))

let mutable private cursor = 0
let mutable private startRow = 0
let mutable private count = 0

let putByte (b: int) =
    if cursor < int (rowEnd count) then
        kWr8 logCrashBase (cursor * 1<bytes>) b
        cursor <- cursor + 1

let text (s: string) =
    cursor <- cursor + int (strCopyBytes s (kAdd logCrashBase (cursor * 1<bytes>)) (rowEnd count - cursor * 1<bytes>))

let hex (v: int64) =
    let mutable shift = 60
    while shift >= 0 do
        let d = int ((v >>> shift) &&& 15L)
        putByte (if d < 10 then 48 + d else 87 + d)
        shift <- shift - 4

// Literal divisors keep the fault path free of exception allocations.
let rec private number (n: int) =
    if n >= 10 then number (n / 10)
    putByte (48 + n % 10)

let line () =
    if cursor > startRow then
        kWr16 logCrashBase (rowEnd count) cursor
        count <- count + 1
        startRow <- cursor

let beginReport (apic: int) (pid: int) =
    let p = logCrashBase
    kZero p 65536<bytes>
    cursor <- dataStart
    startRow <- cursor
    count <- 0
    kWr64 p 16<bytes> (int64 logBootCount)
    if lyrTimeTscPerUs > 0L then
        kWr64 p 24<bytes> (int64 (cycles ()) - logStartTicks)
        kWr32 p 44<bytes> (int lyrTimeTscPerUs)
    kWr32 p 32<bytes> apic
    kWr32 p 36<bytes> pid
    text "RBT-CRASH build="; hex build; hex buildHi
    text " base="; hex image; text " imageBytes="; hex imageBytes; line ()
    text "boot="; number logBootCount; text " cpu="; number apic; text " pid="; number pid
    text " process="
    if pid = 0 then text "kernel"
    else
        let mutable i = 0
        while i < 15 && rtProcNameAt pid i <> 0 do
            putByte (rtProcNameAt pid i)
            i <- i + 1
    line ()
    // Raw scalar snapshots only: the scheduler or allocator may have been
    // interrupted while updating them. Never wait for a seqlock or spinlock.
    text "scheduler online="; number rtOnlineCpus
    if pid <> 0 then
        let recp = kptrOf (rtProcRec pid)
        text " state="; number (int (kRd64 recp 0<bytes>))
        text " assignedCpu="; number (int (kRd64 recp 72<bytes>))
    text " freePages="; number (rtFreePageSnapshot ()); line ()

let private ringByte (pos: int64) =
    kRd8 logRingBase (int (pos &&& int64 (logRingSize - 1)) * 1<bytes>)

let private tail () =
    text "--- log tail ---"; line ()
    let stop = logRingPos
    if logRingBase <> kptrNull && logRingSize > 0 && stop > 0L then
        // Scan backward to include the newest complete lines. Budget two
        // index bytes per newline and for a possible unterminated last line.
        let limit = max 0L (stop - int64 logRingSize)
        let mutable pos = stop
        let mutable room = int (rowEnd count) - cursor
        while pos > limit && room >= 3 do
            pos <- pos - 1L
            room <- room - (if ringByte pos = 10 then 3 else 1)
        // Never start midway through a message (in particular a secret).
        if pos > 0L then
            while pos < stop && ringByte pos <> 10 do pos <- pos + 1L
        while pos < stop do
            let b = ringByte pos
            if b = 10 then line ()
            elif b <> 13 then putByte b
            pos <- pos + 1L
        line ()

let finish () =
    tail ()
    kWr32 logCrashBase 40<bytes> count
    kWr64 logCrashBase 8<bytes> (checksum logCrashBase)
    // x86 store ordering publishes the seal last, before any console or GPU I/O.
    kWr64 logCrashBase 0<bytes> magic
    ArchHw.wbinvd ()

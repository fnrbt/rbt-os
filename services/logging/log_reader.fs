module LogReader

// Read-only snapshots. A cursor is the next sequence, never an address or
// a pin on a producer's storage. A gap is reported rather than retried.
let current = 0
let previous = 1
let crash = 2

type Entry =
    { Seq: int64; Boot: int64; Us: int64; Cpu: int; Pid: int
      Level: int; Source: string; EventId: int; Text: string }

let levelName level =
    match level with
    | 0 -> "TRACE"
    | 1 -> "DEBUG"
    | 2 -> "INFO"
    | 3 -> "WARN"
    | 4 -> "ERROR"
    | _ -> "FATAL"

let private lower c = if c >= 65 && c <= 90 then c + 32 else c
let private at (s: string) i (word: string) =
    let mutable n = 0
    if i + word.Length <= s.Length then
        while n < word.Length && lower (int s.[i+n]) = lower (int word.[n]) do n <- n + 1
    n = word.Length

let private same (a: string) (b: string) = a.Length = b.Length && at a 0 b
let private contains (s: string) (word: string) =
    let mutable i = 0
    let last = s.Length - word.Length
    while i <= last && not (at s i word) do i <- i + 1
    i <= last

// Reject the entire field, including quoted or whitespace-separated values.
// Never pass terminal control sequences to the SSH transport or export files.
let redact (line: string) =
    let mutable i = 0
    let mutable privateField = false
    while not privateField && i < line.Length do
        let c = lower (int line.[i])
        privateField <-
            match c with
            | 97 -> at line i "authorization:" || at line i "api_key" || at line i "api-key"
            | 98 -> at line i "bearer "
            | 99 -> at line i "cookie:" || at line i "credential="
            | 112 -> at line i "password" || at line i "passwd" || at line i "passphrase" ||
                     at line i "pass=" || at line i "psk=" || at line i "pin=" || at line i "private key"
            | 115 -> at line i "secret" || at line i "sessionid="
            | 116 -> at line i "token=" || at line i "token:" || at line i "token "
            | 58 -> at line i "://" && (contains line "@" || contains line "?")
            | _ -> c < 32 || c = 127 || (c >= 128 && c <= 159)
        i <- i + 1
    if privateField then "[redacted]" else line

let private isHex c = (c >= 48 && c <= 57) || (c >= 97 && c <= 102)
let redactExport (line: string) =
    let s = redact line
    let mutable i = 0
    let mutable identifier = false
    while not identifier && i < s.Length do
        let c = lower (int s.[i])
        if isHex c || c = 58 then
            let mutable dots = 0
            let mutable colons = 0
            let mutable j = i
            let mutable scanning = true
            while scanning && j < s.Length do
                let b = lower (int s.[j])
                if b = 46 then dots <- dots + 1
                elif b = 58 then colons <- colons + 1
                elif not (isHex b) then scanning <- false
                if scanning then j <- j + 1
            identifier <- dots >= 3 || colons >= 3 || (colons = 2 && contains s "::")
            i <- j
        else
            identifier <- at s i "ssid" || at s i "user=" || at s i "serial=" || at s i "hostname=" ||
                          at s i "mac=" || at s i "hostkey " || at s i "://" || c = 64
            i <- i + 1
    if identifier then "[identifier redacted]" else s

let private severity (s: string) =
    if contains s "panic" || contains s "fatal" then 5
    elif contains s "fail" || contains s "error:" || contains s "[error]" || contains s "timed out" ||
         contains s "invalid " || contains s "denied" || contains s "unhandled" then 4
    elif contains s "warn" || contains s "timeout" || contains s "slow " || contains s "dropped " || contains s "unavailable" then 3
    elif contains s "[debug]" then 1
    elif contains s "[trace]" then 0
    else 2

let private sourceName (s: string) =
    if s.Length > 2 && s.[0] = '[' then
        let mutable j = 1
        while j < s.Length && j <= 48 && s.[j] <> ']' && s.[j] <> ' ' do j <- j + 1
        if j > 1 && j < s.Length && j <= 48 then s.Substring(1, j - 1) else "Kernel"
    else "Kernel"

let group (entry: Entry) =
    let s = entry.Source
    if at s 0 "iwl" || at s 0 "wifi" || at s 0 "wlan" || at s 0 "wpa" || at s 0 "mt79" ||
       ((same s "FW" || same s "PCI" || same s "Kernel") &&
        (contains entry.Text "iwlwifi" || contains entry.Text "8086:095a" || contains entry.Text "mt79")) then "Wi-Fi"
    elif at s 0 "net" || at s 0 "tcp" || at s 0 "ipv" || at s 0 "dhcp" || at s 0 "eth" || at s 0 "ssh" || at s 0 "nd" || at s 0 "e1000" || at s 0 "igc" || at s 0 "rtl" then "Network"
    elif at s 0 "gpu" || at s 0 "gfx" || at s 0 "vga" || at s 0 "intel" || at s 0 "gt" || at s 0 "dpu" || at s 0 "font" then "Graphics"
    elif at s 0 "usb" || at s 0 "xhci" || at s 0 "hid" || at s 0 "kbd" || at s 0 "ps2" || at s 0 "i2c" || at s 0 "input" || at s 0 "bt" then "USB / Input"
    elif at s 0 "nvme" || at s 0 "ahci" || at s 0 "stor" || at s 0 "fat" || at s 0 "vfs" || at s 0 "blk" || at s 0 "scsi" || at s 0 "bdev" || at s 0 "sdhci" then "Storage"
    elif at s 0 "hda" || at s 0 "audio" || at s 0 "uac" then "Audio"
    elif at s 0 "power" || at s 0 "batt" || at s 0 "sleep" || at s 0 "thermal" then "Power"
    elif at s 0 "acpi" || at s 0 "pci" || at s 0 "vtd" || at s 0 "iommu" || at s 0 "amdvi" then "ACPI / PCI"
    elif at s 0 "fw" || at s 0 "firmware" then "Firmware"
    elif at s 0 "proc" || at s 0 "sched" || at s 0 "irq" || at s 0 "gc" || at s 0 "ipc" then "Scheduler"
    elif at s 0 "app" || at s 0 "panel" || at s 0 "desktop" || at s 0 "web" || at s 0 "dinah" || at s 0 "editor" || at s 0 "logs" then "Applications"
    else "Kernel"

let matches (filter: string) (entry: Entry) =
    filter.Length = 0 || same filter "All" || same filter entry.Source || same filter (group entry)

let format (e: Entry) =
    string e.Us + "us " + levelName e.Level + " cpu=" + string e.Cpu + " pid=" + string e.Pid +
    " #" + string e.Seq + " " + e.Source + (if e.EventId = 0 then " " else " event=" + string e.EventId + " ") + e.Text

// Immutable, verified USB archive. One importer publishes the offset table
// once, after all bounds have been checked. No on-media pointers are trusted.
let private archive () = kRdPtr baseRaw 272<bytes>
let installPrevious (boot: int64) (first: int64) (count: int) (data: KPtr) (bytes: int) =
    if logPrevSlot >= 0 || boot <= 0L || first < 0L || first > 0x4000000000000000L ||
       count < 1 || count > logPersistRecords || data = kptrNull || bytes < 32 || bytes > 4194304 then false
    else
        let pages = (32 + 4 * count + 4095) / 4096
        let table = pageAllocContiguousK pages
        if table = kptrNull then false
        else
            let mutable off = 0
            let mutable i = 0
            while i < count && off <= bytes - 32 do
                let p = kAdd data (off * 1<bytes>)
                let a = kRd32 p 24<bytes>
                let b = kRd32 p 28<bytes>
                let level = kRd32 p 16<bytes>
                if a < 1 || a > 48 || b < 0 || b > 512 || level < 0 || level > 5 then off <- bytes + 1
                else
                    kWr32 table ((32 + 4 * i) * 1<bytes>) off
                    off <- (off + 32 + a + b + 7) &&& ~~~7
                    i <- i + 1
            kWr64 table 0<bytes> boot
            kWr64 table 8<bytes> first
            kWr64 table 16<bytes> (first + int64 count)
            kWrPtr table 24<bytes> data
            putcLineAcquire ()
            let publish = i = count && off = bytes && archive () = kptrNull
            if publish then kWrPtr baseRaw 272<bytes> table
            putcLineRelease ()
            if not publish then pageFreeContiguousK table (pages * 1<pages>)
            publish

let private archiveField offset =
    let p = archive ()
    if p = kptrNull then 0L else kRd64 p offset

let bootId source =
    if source = current then int64 logBootCount
    elif source = crash then LogCrash.bootId ()
    elif source <> previous then 0L
    elif logPrevSlot >= 0 then int64 (logBootCount - 1)
    else archiveField 0<bytes>

let head source =
    if source = current then logRecordHead
    elif source = crash then LogCrash.head ()
    elif source <> previous then 0L
    elif logPrevSlot >= 0 then logPrevCount
    else archiveField 16<bytes>

let private ring source = if source = current then logRingBase else logSlotAddr logPrevSlot
let private capacity source = if source = current then logRecordCount else logPersistRecords
let private size source = if source = current then logRingSize else logPersistSlotSize
let private indexBase source = if source = current then logRecordBase else kAdd (ring source) (logPersistSlotSize * 1<bytes>)
let private safeStart source =
    // A producer may already be copying one record past the published head.
    if source = current then max 0L (logRingPos - int64 logRingSize + 256L)
    else max 0L (logPrevPos - int64 logPersistSlotSize)

let oldest source =
    if source = previous && logPrevSlot < 0 then archiveField 8<bytes>
    elif source <> current && source <> previous then 0L
    else
        let cap = capacity source
        let mutable hi = head source
        let mutable lo = max 0L (hi - int64 cap)
        let limit = safeStart source
        if limit > 0L then
            let index = indexBase source
            while lo < hi do
                let mid = lo + ((hi - lo) >>> 1)
                let p = logRecordAt index cap mid
                if kRd64 p 0<bytes> <> mid + 1L || kRd64 p 8<bytes> < limit then lo <- mid + 1L
                else hi <- mid
        lo

let private readArchive seq =
    let a = archive ()
    let i = seq - kRd64 a 8<bytes>
    if i < 0L then None
    else
        let off = kRd32 a ((32 + 4 * int i) * 1<bytes>)
        let p = kAdd (kRdPtr a 24<bytes>) (off * 1<bytes>)
        let n = kRd32 p 24<bytes>
        let text = kAdd p ((32 + n) * 1<bytes>)
        Some { Seq = seq; Boot = kRd64 a 0<bytes>; Us = kRd64 p 0<bytes>; Cpu = kRd32 p 8<bytes>
               Pid = kRd32 p 12<bytes>; Level = kRd32 p 16<bytes>; EventId = kRd32 p 20<bytes>
               Source = redact (strFromBytes (kAdd p 32<bytes>) (n * 1<bytes>))
               Text = redact (strFromBytes text (kRd32 p 28<bytes> * 1<bytes>)) }

let private readRing source seq =
    let p = logRecordAt (indexBase source) (capacity source) seq
    if kRd64 p 0<bytes> <> seq + 1L then None
    else
        let start = kRd64 p 8<bytes>
        let ticks = kRd64 p 16<bytes>
        let info = kRd32 p 24<bytes>
        let tag = kRd32 p 28<bytes>
        let len = info &&& 65535
        let finish = if source = current then logRingPos else logPrevPos
        if start < safeStart source || len < 1 || len > 256 || start > finish - int64 len then None
        else
            // Indexed journals do not use the base block's fallback ring.
            // One stable 256-byte staging row per reader PID; copy before
            // decoding UTF-8 so even a GC pause cannot tear a string.
            let buf = baseRawAt (baseRawOffLogRing + int (selfPid ()) * 256)
            let rb = ring source
            let n = size source
            let off = int start &&& (n - 1)
            let first = min len (n - off)
            kCopy buf (kAdd rb (off * 1<bytes>)) (first * 1<bytes>)
            if first < len then kCopy (kAdd buf (first * 1<bytes>)) rb ((len - first) * 1<bytes>)
            if start < safeStart source || kRd64 p 0<bytes> <> seq + 1L then None
            else
                let mutable a = 0
                let mutable b = len
                while a < b && (kRd8 buf (a * 1<bytes>) = 13 || kRd8 buf (a * 1<bytes>) = 10) do a <- a + 1
                while b > a && (kRd8 buf ((b-1) * 1<bytes>) = 13 || kRd8 buf ((b-1) * 1<bytes>) = 10) do b <- b - 1
                let text = redact (strFromBytes (kAdd buf (a * 1<bytes>)) ((b-a) * 1<bytes>))
                let rate = if source = current then lyrTimeTscPerUs else logPrevRate
                let level = tag &&& 7
                Some { Seq = seq; Boot = bootId source; Us = max 0L ticks / max 1L rate
                       Cpu = (info >>> 16) &&& 255; Pid = (info >>> 24) &&& 127
                       Level = if level > 0 && level <= 6 then level - 1 else severity text
                       Source = sourceName text; EventId = tag >>> 3; Text = text }

let read source seq =
    if seq < 0L || seq >= head source then None
    elif source = crash then
        match LogCrash.read seq with
        | None -> None
        | Some s ->
            Some { Seq = seq; Boot = LogCrash.bootId (); Us = LogCrash.us (); Cpu = LogCrash.cpu (); Pid = LogCrash.pid ()
                   Level = 5; Source = "Panic"; EventId = 1; Text = redact s }
    elif source = previous && logPrevSlot < 0 then readArchive seq
    else readRing source seq

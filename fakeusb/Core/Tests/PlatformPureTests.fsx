/// Pure deterministic edge-case checks for SDHCI CSD/CID parsers (os/sdhci.fs),
/// HDA power/mic/connection helpers (os/hda.fs), and VT-d/AMD-Vi QI/command-ring
/// guards (os/vtd.fs, os/amdvi.fs). Verifies the copied pure helper bodies appear
/// verbatim in the kernel sources so they cannot drift.
///
/// Run: dotnet fsi fakeusb/Core/Tests/PlatformPureTests.fsx

open System
open System.IO

let private repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", ".."))

let private isOnes32 (v: int) = v = -1

// ---- Verbatim pure helpers from os/sdhci.fs ----
let private sdParseCsd (r3: int) (r2: int) (r1: int) (r0: int) (highCapacity: bool) : int64 =
    if isOnes32 r3 && isOnes32 r2 && isOnes32 r1 && isOnes32 r0 then 0L
    else
        let format = (r3 >>> 22) &&& 3
        let readLen = (r2 >>> 8) &&& 15
        if r2 &&& 0x4000 = 0 then 0L // no block-read command class (CCC bit 2)
        elif format = 1 && highCapacity && readLen = 9 then
            let size = (r1 >>> 8) &&& 0x3FFFFF
            (int64 size + 1L) * 1024L
        elif format = 0 && not highCapacity && readLen >= 9 && readLen <= 11 then
            let size = ((r2 &&& 3) <<< 10) ||| ((r1 >>> 22) &&& 1023)
            let mult = (r1 >>> 7) &&& 7
            (int64 size + 1L) <<< (mult + readLen - 7)
        else 0L

let private sdCsdWritable (r2: int) (r0: int) : bool =
    not (isOnes32 r2) && not (isOnes32 r0) &&
    r2 &&& 0x10000 <> 0 && (r0 >>> 14) &&& 15 = 9 && r0 &&& 0x30 = 0

let private sdParseCid (r3: int) (r2: int) (r1: int) (r0: int) (mmc: bool) : struct (int * int * int) =
    if isOnes32 r3 && isOnes32 r2 && isOnes32 r1 && isOnes32 r0 then struct (0, 0, 0)
    elif mmc then
        let mid = (r3 >>> 16) &&& 0xFF
        let oid = r3 &&& 0xFF
        let psn = ((r1 &&& 0xFF) <<< 24) ||| ((r0 >>> 8) &&& 0xFFFFFF)
        struct (mid, oid, psn)
    else
        let mid = (r3 >>> 16) &&& 0xFF
        let oid = r3 &&& 0xFFFF
        let psn = ((r1 &&& 0xFFFF) <<< 16) ||| ((r0 >>> 16) &&& 0xFFFF)
        struct (mid, oid, psn)

// ---- Verbatim pure helpers from os/hda.fs ----
let private hdaDecodeConnections (dest: int[]) count (word: int) bits entries =
    if entries = 0 then count
    elif (bits <> 8 && bits <> 16) || count < 0 || count >= dest.Length || entries < 0 || entries > 32 / bits then -1
    else
        let mask = (1 <<< (bits - 1)) - 1
        let mutable n = count
        let mutable i = 0
        while i < entries && n >= 0 do
            let raw = word >>> (i * bits)
            let last = raw &&& mask
            let range = raw &&& (mask + 1) <> 0
            let first = if not range then last elif n = 0 then 0 else dest.[n - 1] + 1
            if first = 0 || first > last || last - first >= dest.Length - n then n <- -1
            else
                for v = first to last do
                    dest.[n] <- v
                    n <- n + 1
            i <- i + 1
        n

let private hdaPowerStateMatch (raw: int) (target: int) : int =
    if raw = -1 || (raw &&& 0x100) <> 0 || (target = 0 && (raw &&& 0x400) <> 0) then -1
    elif ((raw >>> 4) &&& 0xF) = (target &&& 0xF) then 1
    else 0

let private hdaPickHeadsetMic (dev: int) (conn: int) (caps: int) : int =
    if (caps &&& 0x200) <> 0 || conn = 1 then 0
    elif dev = 0xA && conn = 2 then 3   // fixed internal mic
    elif dev = 0xA then 2               // external / combo headset mic jack
    elif dev = 8 then 1                 // line-in fallback
    else 0

// ---- Verbatim pure helpers from os/vtd.fs ----
let private vtdQiHasSpace (head: int64) (tail: int) : bool =
    head >= 0L && head < 4096L && (head &&& 15L) = 0L &&
    tail >= 0 && tail < 4096 && (tail &&& 15) = 0 &&
    (let h = int head
     let next = (tail + 16) &&& 4095
     let finish = (next + 16) &&& 4095
     next <> h && finish <> h)

let private vtdFstsQiOk (fsts: int) : bool =
    not (isOnes32 fsts) && (fsts &&& 0x70) = 0

let private vtdGstsQiEnabled (gsts: int) : bool =
    not (isOnes32 gsts) && (gsts &&& 0x04000000) <> 0

// ---- Verbatim pure helpers from os/amdvi.fs ----
let private amdViStatusOk (status: int64) : bool =
    status <> -1L && (status &&& 0x19L) = 0x18L

let private amdViCmdHasSpace (headBytes: int64) (nextIdx: int) (pending: int) (count: int) : bool =
    headBytes >= 0L && headBytes < 4096L && (headBytes &&& 15L) = 0L &&
    nextIdx >= 0 && nextIdx < 256 &&
    pending >= 0 && count > 0 && pending + count < 256 &&
    (let headIdx = int (headBytes >>> 4)
     let mutable ok = true
     let mutable k = 1
     while k <= count && ok do
         if ((nextIdx + k) &&& 255) = headIdx then ok <- false
         k <- k + 1
     ok)

// ---- Test harness ----
let mutable private passed = 0
let mutable private failed = 0

let private check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let private normalizeLines (s: string) =
    s.Replace("\r\n", "\n").Split('\n') |> Array.map (fun l -> l.TrimEnd())

let private containsBlock (fileRel: string) (block: string) =
    let text = File.ReadAllText(Path.Combine(repoRoot, fileRel)).Replace("\r\n", "\n")
    text.Contains(block.Replace("\r\n", "\n"))

// Verify verbatim source match against os/sdhci.fs and os/hda.fs.
check "source sync: sdParseCsd" (containsBlock "os/sdhci.fs" """let sdParseCsd (r3: int) (r2: int) (r1: int) (r0: int) (highCapacity: bool) : int64 =
    if isOnes32 r3 && isOnes32 r2 && isOnes32 r1 && isOnes32 r0 then 0L
    else
        let format = (r3 >>> 22) &&& 3
        let readLen = (r2 >>> 8) &&& 15
        if r2 &&& 0x4000 = 0 then 0L // no block-read command class (CCC bit 2)
        elif format = 1 && highCapacity && readLen = 9 then
            let size = (r1 >>> 8) &&& 0x3FFFFF
            (int64 size + 1L) * 1024L
        elif format = 0 && not highCapacity && readLen >= 9 && readLen <= 11 then
            let size = ((r2 &&& 3) <<< 10) ||| ((r1 >>> 22) &&& 1023)
            let mult = (r1 >>> 7) &&& 7
            (int64 size + 1L) <<< (mult + readLen - 7)
        else 0L""")

check "source sync: sdCsdWritable" (containsBlock "os/sdhci.fs" """let sdCsdWritable (r2: int) (r0: int) : bool =
    not (isOnes32 r2) && not (isOnes32 r0) &&
    r2 &&& 0x10000 <> 0 && (r0 >>> 14) &&& 15 = 9 && r0 &&& 0x30 = 0""")

check "source sync: sdParseCid" (containsBlock "os/sdhci.fs" """let sdParseCid (r3: int) (r2: int) (r1: int) (r0: int) (mmc: bool) : struct (int * int * int) =
    if isOnes32 r3 && isOnes32 r2 && isOnes32 r1 && isOnes32 r0 then struct (0, 0, 0)
    elif mmc then
        let mid = (r3 >>> 16) &&& 0xFF
        let oid = r3 &&& 0xFF
        let psn = ((r1 &&& 0xFF) <<< 24) ||| ((r0 >>> 8) &&& 0xFFFFFF)
        struct (mid, oid, psn)
    else
        let mid = (r3 >>> 16) &&& 0xFF
        let oid = r3 &&& 0xFFFF
        let psn = ((r1 &&& 0xFFFF) <<< 16) ||| ((r0 >>> 16) &&& 0xFFFF)
        struct (mid, oid, psn)""")

check "source sync: hdaDecodeConnections" (containsBlock "os/hda.fs" """let hdaDecodeConnections (dest: int[]) count (word: int) bits entries =
    if entries = 0 then count
    elif (bits <> 8 && bits <> 16) || count < 0 || count >= dest.Length || entries < 0 || entries > 32 / bits then -1
    else
        let mask = (1 <<< (bits - 1)) - 1
        let mutable n = count
        let mutable i = 0
        while i < entries && n >= 0 do
            let raw = word >>> (i * bits)
            let last = raw &&& mask
            let range = raw &&& (mask + 1) <> 0
            let first = if not range then last elif n = 0 then 0 else dest.[n - 1] + 1
            if first = 0 || first > last || last - first >= dest.Length - n then n <- -1
            else
                for v = first to last do
                    dest.[n] <- v
                    n <- n + 1
            i <- i + 1
        n""")

check "source sync: hdaPowerStateMatch" (containsBlock "os/hda.fs" """let hdaPowerStateMatch (raw: int) (target: int) : int =
    if raw = -1 || (raw &&& 0x100) <> 0 || (target = 0 && (raw &&& 0x400) <> 0) then -1
    elif ((raw >>> 4) &&& 0xF) = (target &&& 0xF) then 1
    else 0""")

check "source sync: hdaPickHeadsetMic" (containsBlock "os/hda.fs" """let hdaPickHeadsetMic (dev: int) (conn: int) (caps: int) : int =
    if (caps &&& 0x200) <> 0 || conn = 1 then 0
    elif dev = 0xA && conn = 2 then 3   // fixed internal mic
    elif dev = 0xA then 2               // external / combo headset mic jack
    elif dev = 8 then 1                 // line-in fallback
    else 0""")

// ---- sdParseCsd edge cases ----
let csdV2R3 = 1 <<< 22
let csdV2R2 = 0x4000 ||| (9 <<< 8) // CCC bit 2 + READ_BL_LEN = 9
check "sdParseCsd: all-ones returns 0" (sdParseCsd -1 -1 -1 -1 true = 0L && sdParseCsd -1 -1 -1 -1 false = 0L)
check "sdParseCsd: all-zeros returns 0" (sdParseCsd 0 0 0 0 true = 0L && sdParseCsd 0 0 0 0 false = 0L)
check "sdParseCsd: missing CCC bit 2 returns 0" (sdParseCsd csdV2R3 (9 <<< 8) 0 0 true = 0L)
check "sdParseCsd: v2 min capacity (C_SIZE=0 -> 1024 blocks)" (sdParseCsd csdV2R3 csdV2R2 0 0 true = 1024L)
check "sdParseCsd: v2 512 MiB (C_SIZE=1023)" (sdParseCsd csdV2R3 csdV2R2 (1023 <<< 8) 0 true = 1048576L)
check "sdParseCsd: v2 max 22-bit C_SIZE" (sdParseCsd csdV2R3 csdV2R2 (0x3FFFFF <<< 8) 0 true = 4294967296L)
check "sdParseCsd: v2 wrong READ_BL_LEN rejected" (sdParseCsd csdV2R3 (0x4000 ||| (10 <<< 8)) 0 0 true = 0L)
check "sdParseCsd: v2 rejected when highCapacity=false" (sdParseCsd csdV2R3 csdV2R2 (1023 <<< 8) 0 false = 0L)
check "sdParseCsd: v1 min (READ_BL_LEN=9, MULT=0, C_SIZE=0 -> 4 blocks)" (sdParseCsd 0 (0x4000 ||| (9 <<< 8)) 0 0 false = 4L)
check "sdParseCsd: v1 split C_SIZE max (4095) with READ_BL_LEN=10 MULT=3" (
    sdParseCsd 0 (0x4000 ||| (10 <<< 8) ||| 3) ((0x3FF <<< 22) ||| (3 <<< 7)) 0 false = (4096L <<< 6))
check "sdParseCsd: v1 READ_BL_LEN=11 allowed" (sdParseCsd 0 (0x4000 ||| (11 <<< 8)) 0 0 false = 16L)
check "sdParseCsd: v1 READ_BL_LEN=12 rejected" (sdParseCsd 0 (0x4000 ||| (12 <<< 8)) 0 0 false = 0L)
check "sdParseCsd: v1 READ_BL_LEN=8 rejected" (sdParseCsd 0 (0x4000 ||| (8 <<< 8)) 0 0 false = 0L)
check "sdParseCsd: v1 rejected when highCapacity=true" (sdParseCsd 0 (0x4000 ||| (9 <<< 8)) 0 0 true = 0L)
check "sdParseCsd: unsupported format 2/3 rejected" (
    sdParseCsd (2 <<< 22) csdV2R2 0 0 true = 0L && sdParseCsd (3 <<< 22) csdV2R2 0 0 false = 0L)

// ---- sdCsdWritable edge cases ----
let wrR2 = 0x10000
let wrR0 = 9 <<< 14
check "sdCsdWritable: valid writable" (sdCsdWritable wrR2 wrR0)
check "sdCsdWritable: all-ones rejected" (not (sdCsdWritable -1 wrR0) && not (sdCsdWritable wrR2 -1))
check "sdCsdWritable: missing CCC bit 4 rejected" (not (sdCsdWritable 0 wrR0))
check "sdCsdWritable: WRITE_BL_LEN 8 or 10 rejected" (not (sdCsdWritable wrR2 (8 <<< 14)) && not (sdCsdWritable wrR2 (10 <<< 14)))
check "sdCsdWritable: TMP_WRITE_PROTECT rejected" (not (sdCsdWritable wrR2 (wrR0 ||| 0x10)))
check "sdCsdWritable: PERM_WRITE_PROTECT rejected" (not (sdCsdWritable wrR2 (wrR0 ||| 0x20)))
check "sdCsdWritable: both WP bits rejected" (not (sdCsdWritable wrR2 (wrR0 ||| 0x30)))

// ---- sdParseCid edge cases ----
check "sdParseCid: all-ones SD and eMMC return (0,0,0)" (
    sdParseCid -1 -1 -1 -1 false = struct (0, 0, 0) &&
    sdParseCid -1 -1 -1 -1 true = struct (0, 0, 0))
check "sdParseCid: SD extracts MID, 16-bit OID, split 32-bit PSN" (
    let r3 = (0xAB <<< 16) ||| 0x5344
    let r1 = (0x7FFF <<< 16) ||| 0x1234
    let r0 = (0x5678 <<< 16) ||| 0x00FF
    sdParseCid r3 0 r1 r0 false = struct (0xAB, 0x5344, 0x12345678))
check "sdParseCid: eMMC extracts MID, 8-bit OID, split 32-bit PSN" (
    let r3 = (0xCD <<< 16) ||| 0xFF42
    let r1 = (0x7FFF <<< 8) ||| 0x12
    let r0 = (0x345678 <<< 8) ||| 0xAB
    sdParseCid r3 0 r1 r0 true = struct (0xCD, 0x42, 0x12345678))

// ---- hdaPowerStateMatch edge cases ----
check "hdaPowerStateMatch: -1 returns -1" (hdaPowerStateMatch -1 0 = -1 && hdaPowerStateMatch -1 3 = -1)
check "hdaPowerStateMatch: PS-Error returns -1 even if PS-Act matches" (hdaPowerStateMatch 0x100 0 = -1 && hdaPowerStateMatch 0x133 3 = -1)
check "hdaPowerStateMatch: PS-SettingsReset fatal on D0" (hdaPowerStateMatch 0x400 0 = -1 && hdaPowerStateMatch 0x403 0 = -1)
check "hdaPowerStateMatch: PS-SettingsReset allowed on D3 match" (hdaPowerStateMatch 0x430 3 = 1)
check "hdaPowerStateMatch: D0/D1/D3 match returns 1" (
    hdaPowerStateMatch 0x00 0 = 1 && hdaPowerStateMatch 0x11 1 = 1 && hdaPowerStateMatch 0x33 3 = 1)
check "hdaPowerStateMatch: mismatch returns 0 (pending)" (
    hdaPowerStateMatch 0x30 0 = 0 && hdaPowerStateMatch 0x03 3 = 0)
check "hdaPowerStateMatch: target masked to 4 bits" (hdaPowerStateMatch 0x30 0x13 = 1)

// ---- hdaPickHeadsetMic edge cases ----
check "hdaPickHeadsetMic: digital pin rejected" (
    hdaPickHeadsetMic 0xA 2 0x200 = 0 && hdaPickHeadsetMic 0xA 0 0x200 = 0 && hdaPickHeadsetMic 8 0 0x200 = 0)
check "hdaPickHeadsetMic: unconnected pin rejected" (hdaPickHeadsetMic 0xA 1 0 = 0 && hdaPickHeadsetMic 8 1 0 = 0)
check "hdaPickHeadsetMic: fixed internal mic rank 3" (hdaPickHeadsetMic 0xA 2 0 = 3)
check "hdaPickHeadsetMic: external/combo mic jack rank 2" (hdaPickHeadsetMic 0xA 0 0 = 2 && hdaPickHeadsetMic 0xA 3 0 = 2)
check "hdaPickHeadsetMic: line-in fallback rank 1" (hdaPickHeadsetMic 8 0 0 = 1 && hdaPickHeadsetMic 8 2 0 = 1)
check "hdaPickHeadsetMic: non-capture devs rank 0" (
    hdaPickHeadsetMic 0 0 0 = 0 && hdaPickHeadsetMic 1 2 0 = 0 && hdaPickHeadsetMic 2 0 0 = 0)

// ---- hdaDecodeConnections edge cases ----
let buf4 = Array.zeroCreate<int> 4
let buf6 = Array.zeroCreate<int> 6
check "hdaDecodeConnections: entries=0 leaves count" (hdaDecodeConnections buf4 2 0x1234 8 0 = 2)
check "hdaDecodeConnections: invalid bits rejected" (
    hdaDecodeConnections buf4 0 1 4 1 = -1 && hdaDecodeConnections buf4 0 1 32 1 = -1 && hdaDecodeConnections buf4 0 1 0 1 = -1)
check "hdaDecodeConnections: invalid count/entries rejected" (
    hdaDecodeConnections buf4 -1 1 8 1 = -1 &&
    hdaDecodeConnections buf4 4 1 8 1 = -1 &&
    hdaDecodeConnections buf4 0 1 8 -1 = -1 &&
    hdaDecodeConnections buf4 0 1 8 5 = -1 &&
    hdaDecodeConnections buf4 0 1 16 3 = -1)
check "hdaDecodeConnections: 8-bit single entries" (
    let n = hdaDecodeConnections buf4 0 0x040302 8 3
    n = 3 && buf4.[0..2] = [| 2; 3; 4 |])
check "hdaDecodeConnections: 8-bit range exact fit" (
    let n = hdaDecodeConnections buf4 0 0x8502 8 2
    n = 4 && buf4.[0..3] = [| 2; 3; 4; 5 |])
check "hdaDecodeConnections: 8-bit range overflow rejected" (hdaDecodeConnections buf4 0 0x8602 8 2 = -1)
check "hdaDecodeConnections: 8-bit leading range rejected" (hdaDecodeConnections buf4 0 0x85 8 1 = -1)
check "hdaDecodeConnections: 8-bit decreasing range rejected" (hdaDecodeConnections buf4 0 0x8205 8 2 = -1)
check "hdaDecodeConnections: 8-bit zero node ID rejected" (hdaDecodeConnections buf4 0 0x00 8 1 = -1)
check "hdaDecodeConnections: 16-bit single + range" (
    let n = hdaDecodeConnections buf6 0 0x80040002 16 2
    n = 3 && buf6.[0..2] = [| 2; 3; 4 |])
check "hdaDecodeConnections: 16-bit zero node ID rejected" (hdaDecodeConnections buf6 0 0x0000 16 1 = -1)

// ---- Source sync for os/vtd.fs, os/amdvi.fs, os/iommu.fs ----
check "source sync: vtdQiHasSpace" (containsBlock "os/vtd.fs" """let vtdQiHasSpace (head: int64) (tail: int) : bool =
    head >= 0L && head < 4096L && (head &&& 15L) = 0L &&
    tail >= 0 && tail < 4096 && (tail &&& 15) = 0 &&
    (let h = int head
     let next = (tail + 16) &&& 4095
     let finish = (next + 16) &&& 4095
     next <> h && finish <> h)""")

check "source sync: vtdFstsQiOk" (containsBlock "os/vtd.fs" """let vtdFstsQiOk (fsts: int) : bool =
    not (isOnes32 fsts) && (fsts &&& 0x70) = 0""")

check "source sync: vtdGstsQiEnabled" (containsBlock "os/vtd.fs" """let vtdGstsQiEnabled (gsts: int) : bool =
    not (isOnes32 gsts) && (gsts &&& 0x04000000) <> 0""")

check "source sync: amdViStatusOk" (containsBlock "os/amdvi.fs" """let amdViStatusOk (status: int64) : bool =
    status <> -1L && (status &&& 0x19L) = 0x18L""")

check "source sync: amdViCmdHasSpace" (containsBlock "os/amdvi.fs" """let amdViCmdHasSpace (headBytes: int64) (nextIdx: int) (pending: int) (count: int) : bool =
    headBytes >= 0L && headBytes < 4096L && (headBytes &&& 15L) = 0L &&
    nextIdx >= 0 && nextIdx < 256 &&
    pending >= 0 && count > 0 && pending + count < 256 &&
    (let headIdx = int (headBytes >>> 4)
     let mutable ok = true
     let mutable k = 1
     while k <= count && ok do
         if ((nextIdx + k) &&& 255) = headIdx then ok <- false
         k <- k + 1
     ok)""")

let iommuText = File.ReadAllText(Path.Combine(repoRoot, "os/iommu.fs")).Replace("\r\n", "\n")
check "iommu single source of truth: no duplicate VtdIrState/AmdViIrState overlays" (
    not (iommuText.Contains("VtdIrState")) &&
    not (iommuText.Contains("AmdViIrState")) &&
    iommuText.Contains("vtdInterruptStop unit") &&
    iommuText.Contains("amdViInterruptStop unit (ioDomainBdf k)"))

// ---- vtdQiHasSpace edge cases ----
check "vtdQiHasSpace: empty ring at 0" (vtdQiHasSpace 0L 0)
check "vtdQiHasSpace: empty ring at 2048" (vtdQiHasSpace 2048L 2048)
check "vtdQiHasSpace: wrap 4080 -> 0 -> 16 allowed" (vtdQiHasSpace 4080L 4080 && vtdQiHasSpace 32L 4080)
check "vtdQiHasSpace: collision at next (+16) rejected" (not (vtdQiHasSpace 16L 0) && not (vtdQiHasSpace 0L 4080))
check "vtdQiHasSpace: collision at finish (+32) rejected" (not (vtdQiHasSpace 32L 0) && not (vtdQiHasSpace 16L 4080))
check "vtdQiHasSpace: disconnect (-1L) rejected" (not (vtdQiHasSpace -1L 0))
check "vtdQiHasSpace: out-of-range or unaligned head rejected" (
    not (vtdQiHasSpace 4096L 0) && not (vtdQiHasSpace 8L 0) && not (vtdQiHasSpace -16L 0))
check "vtdQiHasSpace: out-of-range or unaligned tail rejected" (
    not (vtdQiHasSpace 0L -16) && not (vtdQiHasSpace 0L 4096) && not (vtdQiHasSpace 0L 8))

// ---- vtdFstsQiOk edge cases ----
check "vtdFstsQiOk: zero ok" (vtdFstsQiOk 0)
check "vtdFstsQiOk: PFO/PPF allowed during QI" (vtdFstsQiOk 0x03 && vtdFstsQiOk 0x02)
check "vtdFstsQiOk: IQE/ICE/ITE rejected" (
    not (vtdFstsQiOk 0x10) && not (vtdFstsQiOk 0x20) && not (vtdFstsQiOk 0x40) && not (vtdFstsQiOk 0x70))
check "vtdFstsQiOk: all-ones disconnect rejected" (not (vtdFstsQiOk -1))

// ---- vtdGstsQiEnabled edge cases ----
check "vtdGstsQiEnabled: QIES set ok" (vtdGstsQiEnabled 0x04000000 && vtdGstsQiEnabled (0x80000000 ||| 0x04000000 ||| 0x02000000))
check "vtdGstsQiEnabled: QIES clear rejected" (not (vtdGstsQiEnabled 0) && not (vtdGstsQiEnabled 0x80000000))
check "vtdGstsQiEnabled: all-ones disconnect rejected" (not (vtdGstsQiEnabled -1))

// ---- amdViStatusOk edge cases ----
check "amdViStatusOk: cmd+event running ok" (amdViStatusOk 0x18L && amdViStatusOk 0x1EL)
check "amdViStatusOk: overflow bit 0 rejected" (not (amdViStatusOk 0x19L))
check "amdViStatusOk: stopped cmd or event ring rejected" (
    not (amdViStatusOk 0L) && not (amdViStatusOk 0x08L) && not (amdViStatusOk 0x10L))
check "amdViStatusOk: disconnect (-1L) rejected" (not (amdViStatusOk -1L))

// ---- amdViCmdHasSpace edge cases ----
check "amdViCmdHasSpace: empty ring allows 1 or 2" (
    amdViCmdHasSpace 0L 0 0 1 && amdViCmdHasSpace 0L 0 0 2)
check "amdViCmdHasSpace: 253 pending allows 2 (total 255)" (amdViCmdHasSpace 48L 0 253 2)
check "amdViCmdHasSpace: 254 pending rejects 2 (would wrap tail onto head)" (not (amdViCmdHasSpace 32L 0 254 2))
check "amdViCmdHasSpace: 254 pending allows 1 (waitCommands final slot)" (amdViCmdHasSpace 32L 0 254 1)
check "amdViCmdHasSpace: 255 pending rejects 1" (not (amdViCmdHasSpace 16L 0 255 1))
check "amdViCmdHasSpace: wrap around 255 -> 0 -> 1" (
    amdViCmdHasSpace (255L * 16L) 255 0 2 &&
    not (amdViCmdHasSpace 0L 255 0 2) &&
    not (amdViCmdHasSpace 16L 255 0 2))
check "amdViCmdHasSpace: disconnect (-1L) rejected" (not (amdViCmdHasSpace -1L 0 0 1))
check "amdViCmdHasSpace: unaligned/out-of-range head rejected" (
    not (amdViCmdHasSpace 8L 0 0 1) && not (amdViCmdHasSpace 4096L 0 0 1) && not (amdViCmdHasSpace -16L 0 0 1))
check "amdViCmdHasSpace: invalid next/pending/count rejected" (
    not (amdViCmdHasSpace 0L -1 0 1) &&
    not (amdViCmdHasSpace 0L 256 0 1) &&
    not (amdViCmdHasSpace 0L 0 -1 1) &&
    not (amdViCmdHasSpace 0L 0 0 0))

printfn "PlatformPureTests: %d passed, %d failed" passed failed
if failed > 0 then exit 1

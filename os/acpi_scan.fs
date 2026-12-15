[<AutoOpen>]
module AcpiScan

// ============================================================================
// Static ACPI namespace scanning without an AML interpreter: the DSDT and
// SSDTs as byte streams; find a device by a _HID/_CID string or EISAID and
// the extent of its Device() body, so drivers can read static resource
// templates out of it. Replace with the AML interpreter's query API (track P)
// when it lands: amlFindDevice + decoded _CRS.
// ============================================================================

// --- ACPI table list (DSDT + SSDTs) ---------------------------------------
let tpdTables : int[] = Array.zeroCreate 32
let mutable tpdTableCount = 0

let tpdAddTable (t: int) =
    if t <> 0 && tpdTableCount < 32 then
        tpdTables.[tpdTableCount] <- t
        tpdTableCount <- tpdTableCount + 1

let tpdNoteSdt (t: int) =
    if t <> 0 && ptrRead32 t = 0x54445353 then tpdAddTable t     // "SSDT"

let tpdCollectTables () =
    tpdTableCount <- 0
    tpdAddTable acpiDsdt
    if acpiRsdp <> 0 then
        let rev = ptrRead8 (acpiRsdp + 15)
        let xsdt = if rev >= 2 then ptrRead64 (acpiRsdp + 24) else 0
        let sdt = if xsdt <> 0 then xsdt else ptrRead32 (acpiRsdp + 16)
        let esz = if xsdt <> 0 then 8 else 4
        if sdt <> 0 then
            let count = (ptrRead32 (sdt + 4) - 36) / esz
            let mutable i = 0
            while i < count do
                let ep = sdt + 36 + i * esz
                tpdNoteSdt (if esz = 8 then ptrRead64 ep else ptrRead32 ep)
                i <- i + 1

// --- AML byte scanning -----------------------------------------------------
let pnp0c50 : int[] = [| 0x50; 0x4E; 0x50; 0x30; 0x43; 0x35; 0x30; 0x00 |]

let amlMatch (p: int) (pat: int[]) =
    let mutable ok = 1
    let mutable i = 0
    while ok = 1 && i < Array.length pat do
        if ptrRead8 (p + i) <> pat.[i] then ok <- 0
        i <- i + 1
    ok

// PkgLength at p: value; amlPkgBytes = its encoded size
let mutable amlPkgBytes = 1
let amlPkgLen (p: int) =
    let b0 = ptrRead8 p
    let n = (b0 >>> 6) &&& 3
    amlPkgBytes <- n + 1
    if n = 0 then b0 &&& 0x3F
    else
        let mutable v = b0 &&& 0x0F
        let mutable i = 1
        while i <= n do
            v <- v ||| (ptrRead8 (p + i) <<< (4 + 8 * (i - 1)))
            i <- i + 1
        v

// the device body (DeviceOp 5B 82) enclosing position p: start / end
let mutable devStart = 0
let mutable devEnd = 0
let amlEnclosingDevice (tbl: int) (p: int) =
    devStart <- 0
    devEnd <- 0
    let mutable q = p - 2
    while devStart = 0 && q > tbl + 36 do
        if ptrRead8 q = 0x5B && ptrRead8 (q + 1) = 0x82 then
            let len = amlPkgLen (q + 2)
            if q + 2 + len > p then
                devStart <- q
                devEnd <- q + 2 + len
        q <- q - 1


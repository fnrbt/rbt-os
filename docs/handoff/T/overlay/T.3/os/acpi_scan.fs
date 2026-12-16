[<AutoOpen>]
module AcpiScan

// ============================================================================
// Static ACPI namespace scanning without an AML interpreter: the DSDT and
// SSDTs as byte streams; find a device by a _HID/_CID string or EISAID and
// the extent of its Device() body, so drivers can read static resource
// templates out of it. Replace with the AML interpreter's query API (track P)
// when it lands: amlFindDevice + decoded _CRS.
//
// int32 port (os/addr.fs): the K twins (tpdTableK, amlMatchK, amlPkgLenK,
// amlEnclosingDeviceK, devStartK/devEndK) take and give KPtr; ported drivers
// use only those. The int originals stay for the not-yet-ported consumer
// (ec.fs) and go when it moves.
// ============================================================================

// --- ACPI table list (DSDT + SSDTs) ---------------------------------------
// Shared table (RC.md 9.3): filled at boot, read by the touchpad, EC and GPIO
// drivers in their own procs, so it is a raw page (32 table addresses, int64
// each), not a module-level F# array.
let mutable tpdTab : KPtr = kptrNull
let mutable tpdTableCount = 0

let tpdTabInit () =
    if int64 tpdTab = 0L then
        let p = pageAllocK ()
        kZero p 4096
        tpdTab <- p

let tpdTableK (i: int) : KPtr = kRdPtr tpdTab (i * 8)

let tpdAddTable (t: KPtr) =
    if int64 t <> 0L && tpdTableCount < 32 then
        tpdTabInit ()
        kWrPtr tpdTab (tpdTableCount * 8) t
        tpdTableCount <- tpdTableCount + 1

let tpdNoteSdt (t: KPtr) =
    if int64 t <> 0L then
        if kRd32 t 0 = 0x54445353 then tpdAddTable t     // "SSDT"

// a 32-bit table pointer (RSDT entry) as a KPtr
let tpdPtr32 (v: int) : KPtr = kptrOf (int64 v &&& 0xFFFFFFFFL)

let tpdCollectSdt (sdt: KPtr) (esz: int) =
    let count = (kRd32 sdt 4 - 36) / esz
    let mutable i = 0
    while i < count do
        let off = 36 + i * esz
        tpdNoteSdt (if esz = 8 then kRdPtr sdt off else tpdPtr32 (kRd32 sdt off))
        i <- i + 1

let tpdCollectTables () =
    tpdTableCount <- 0
    // LEGACY crossing: acpiDsdt / acpiRsdp are int globals of pci.fs (core)
    tpdAddTable (kptrOf (int64 acpiDsdt))
    let rsdp = kptrOf (int64 acpiRsdp)
    if int64 rsdp <> 0L then
        let rev = kRd8 rsdp 15
        let xsdt = if rev >= 2 then kRdPtr rsdp 24 else kptrNull
        if int64 xsdt <> 0L then tpdCollectSdt xsdt 8
        else
            let rsdt = tpdPtr32 (kRd32 rsdp 16)
            if int64 rsdt <> 0L then tpdCollectSdt rsdt 4

// --- AML byte scanning -----------------------------------------------------
[<Immutable>]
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


// --- typed twins (KPtr) --------------------------------------------------------
let amlMatchK (p: KPtr) (pat: int[]) =
    let mutable ok = 1
    let mutable i = 0
    while ok = 1 && i < Array.length pat do
        if kRd8 p i <> pat.[i] then ok <- 0
        i <- i + 1
    ok

let amlPkgLenK (p: KPtr) =
    let b0 = kRd8 p 0
    let n = (b0 >>> 6) &&& 3
    amlPkgBytes <- n + 1
    if n = 0 then b0 &&& 0x3F
    else
        let mutable v = b0 &&& 0x0F
        let mutable i = 1
        while i <= n do
            v <- v ||| (kRd8 p i <<< (4 + 8 * (i - 1)))
            i <- i + 1
        v

// the device body enclosing p, as amlEnclosingDevice; also sets the int
// devStart/devEnd for not-yet-ported readers. 1 = found.
let mutable devStartK = kptrNull
let mutable devEndK = kptrNull
let amlEnclosingDeviceK (tbl: KPtr) (p: KPtr) =
    devStartK <- kptrNull
    devEndK <- kptrNull
    devStart <- 0
    devEnd <- 0
    let lo = kAdd tbl 36
    let mutable found = 0
    let mutable q = kAdd p (-2)
    while found = 0 && kDiff q lo > 0L do
        if kRd8 q 0 = 0x5B && kRd8 q 1 = 0x82 then
            let len = amlPkgLenK (kAdd q 2)
            if kDiff (kAdd q (2 + len)) p > 0L then
                devStartK <- q
                devEndK <- kAdd q (2 + len)
                found <- 1
        q <- kAdd q (-1)
    if found = 1 then
        devStart <- int (int64 devStartK)
        devEnd <- int (int64 devEndK)
    found
